// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.AmbientCredentialTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.DataSources.Athena
open ToolUp.DataSources.BigQuery
open ToolUp.DataSources.Redshift
open ToolUp.DataSources.Synapse
open ToolUp.DataSources.Tests.Support.TestFakes

// ─── A connector uses the host's cloud identity only when the deployment says so ───
//
// Each cloud connector used to fall back to the server's own identity (the
// AWS default credential chain, Google application-default credentials,
// `DefaultAzureCredential`) when a source named no stored credential or set
// the per-source flag asking for it. A config saved through a request could
// therefore run SQL as the server. The grant is now the composition's:
// `create` refuses by name, before any client is built, and
// `createWithAmbientCredentials` grants it per call, as the deployment's
// predicate answers.

/// One cloud connector, with a source a request could save that would
/// have run under the host's identity.
type private Connector = {
    Name: string
    Create: ISecretStore -> IDataSource
    CreateWithAmbient: ISecretStore -> (DataSourceCallContext -> bool) -> IDataSource
    /// A valid source with no stored credential that would have used the
    /// host's identity.
    Ambient: DataSourceConfig
}

/// As a request saves it: no credential key at all.
let private apiSaved (c: DataSourceConfig) = { c with CredentialKey = "" }

let private connectors = [
    {
        Name = "Athena"
        Create = AthenaDataSource.create
        CreateWithAmbient = AthenaDataSource.createWithAmbientCredentials
        Ambient =
            config "ath-1" AthenaDataSource.Kind [
                "region", "eu-west-2"
                "database", "analytics"
                "output_location", "s3://staging/athena/"
            ]
    }
    {
        Name = "BigQuery"
        Create = BigQueryDataSource.create
        CreateWithAmbient = BigQueryDataSource.createWithAmbientCredentials
        Ambient =
            config "bq-1" BigQueryDataSource.Kind [
                "project_id", "billing-project"
                "dataset_id", "analytics"
                "use_default_credentials", "true"
            ]
    }
    {
        Name = "Redshift"
        Create = RedshiftDataSource.create
        CreateWithAmbient = RedshiftDataSource.createWithAmbientCredentials
        Ambient =
            config "rs-1" RedshiftDataSource.Kind [
                "region", "us-east-1"
                "database", "dev"
                "workgroup_name", "analytics"
            ]
    }
    {
        Name = "Synapse"
        Create = SynapseDataSource.create
        CreateWithAmbient = SynapseDataSource.createWithAmbientCredentials
        Ambient =
            config "syn-1" SynapseDataSource.Kind [
                "server", "ws-ondemand.sql.azuresynapse.net"
                "database", "analytics"
                "auth", "aad-default"
            ]
    }
]

/// The refusal names the source and the opt-in, so a deployment that
/// relied on the fallback reads what to compose.
let private expectRefused (c: Connector) (source: DataSourceConfig) (result: Result<'T, IngestionError>) =
    match result with
    | Error(SchemaMismatch message) ->
        Expect.stringContains message $"'%s{source.Id}'" $"%s{c.Name}: names the source"
        Expect.stringContains message "host's" $"%s{c.Name}: says it is the host's identity"

        Expect.stringContains
            message
            $"%s{c.Name}DataSource.createWithAmbientCredentials"
            $"%s{c.Name}: names the opt-in"
    | other -> failtestf "%s: expected the ambient-credential refusal; got %A" c.Name other

let private perConnector (c: Connector) =
    testList c.Name [
        testCaseAsync "create refuses an API-saved source with no credential, by name"
        <| async {
            let source = apiSaved c.Ambient
            let ds = c.Create(TestSecretStore())
            let ctx = context "team-a" None source

            let! connect = ds.Connect ctx
            expectRefused c source connect
            let! query = ds.Query(ctx, "select 1")
            expectRefused c source query
        }

        testCaseAsync "create refuses a source whose named credential is not stored"
        <| async {
            let ds = c.Create(TestSecretStore())
            let! connect = ds.Connect(context "team-a" None c.Ambient)
            expectRefused c c.Ambient connect
        }

        testCaseAsync "a grant the deployment's predicate withholds is refused, and the predicate saw the call"
        <| async {
            let seen = ResizeArray<DataSourceCallContext>()

            let ds =
                c.CreateWithAmbient (TestSecretStore()) (fun ctx ->
                    seen.Add ctx
                    false)

            let ctx = context "team-a" None (apiSaved c.Ambient)
            let! connect = ds.Connect ctx
            expectRefused c ctx.Config connect
            Expect.equal (List.ofSeq seen) [ ctx ] "the predicate is asked once, with the call's own context"
        }

        testCaseAsync "restricted to declared sources, a look-alike config saved by a request is refused"
        <| async {
            let declared = c.Ambient

            let lookAlike = {
                declared with
                    Name = "saved by a request"
            }

            let ds =
                c.CreateWithAmbient (TestSecretStore()) (fun ctx -> [ declared ] |> List.exists ((=) ctx.Config))

            let! connect = ds.Connect(context "team-a" None lookAlike)
            expectRefused c lookAlike connect
        }
    ]

/// The AWS connectors read a stored credential before any grant is asked
/// for: a malformed one is reported as itself, not as a refusal of the
/// host's identity, and no client is built.
let private storedFirst =
    testList "a stored credential is used first" [
        for c in connectors |> List.filter (fun c -> c.Name = "Athena" || c.Name = "Redshift") do
            testCaseAsync c.Name
            <| async {
                let store = TestSecretStore()
                store.Seed("team-a", c.Ambient.CredentialKey, """{"accessKeyId":"AKIA"}""")
                let! connect = (c.Create store).Connect(context "team-a" None c.Ambient)

                match connect with
                | Error(SchemaMismatch message) ->
                    Expect.stringContains message "secretAccessKey" "the stored credential was parsed"
                | other -> failtestf "expected the stored credential's own error; got %A" other
            }
    ]

[<Tests>]
let tests =
    testList "Ambient credentials are the deployment's grant" [
        yield! connectors |> List.map perConnector
        storedFirst
    ]