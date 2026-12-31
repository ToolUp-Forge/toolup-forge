// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.RedshiftBindingTests

open System
open Amazon.RedshiftDataAPIService.Model
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts
open ToolUp.DataSources.Redshift
open ToolUp.DataSources.Tests.Support.TestFakes

// ─── ToolUp.DataSources.Redshift — bound statements ───────────────
//
// The connector does not bind, and says so by name. The binding laws of the
// data source contract pack judge a connector that declares `Binds`, so what
// runs here is the capability laws, the refusal itself, and the SDK shape
// the refusal rests on.

let private values = [
    BoundValue.Float 0.1
    BoundValue.Int 7L
    BoundValue.Bool true
    BoundValue.Text "it's"
    BoundValue.Text ""
    BoundValue.Categorical "level-a"
    BoundValue.Timestamp(DateTimeOffset(2026, 11, 11, 9, 30, 15, TimeSpan.Zero))
    BoundValue.Decimal "1234567890123456789012345678.9012345678"
    yield! BoundValue.kinds |> List.map BoundValue.Null
]

let private serverless =
    config "rs-bind" RedshiftDataSource.Kind [
        "region", "us-east-1"
        "database", "analytics"
        "workgroup_name", "reporting-wg"
    ]

let private refusalTests =
    testList "the refusal" [
        testCaseAsync "a bound statement is refused by name, whatever it carries, before a credential is read"
        <| async {
            let secrets = ReadCountingSecretStore(TestSecretStore())
            let source = RedshiftDataSource.create secrets
            let ctx = context "test-scope" None serverless

            let reads () =
                secrets.ReadCount("test-scope", serverless.CredentialKey)

            let expected =
                Error(
                    BoundStatementError.NotDeclared {
                        Kind = "Redshift"
                        Capability = ConnectorCapability.Binds
                    }
                )

            Expect.equal
                (values |> List.map BoundValue.kind |> Set.ofList)
                (Set.ofList BoundValue.kinds)
                "every kind is tried"

            for value in values do
                let statement =
                    BoundStatement.ofText "SELECT x FROM t WHERE x = @p"
                    |> BoundStatement.bind "p" value

                let! result = BoundQuery.run source ctx statement
                Expect.equal result expected $"{value} is refused, not rendered"

            let! unparameterised = BoundQuery.run source ctx (BoundStatement.ofText "SELECT 1")
            Expect.equal unparameterised expected "a bound statement with no parameter is refused too"
            Expect.equal (reads ()) 0 "no refusal reached the connector's credential"

            // The control: the same source and context do reach the credential
            // for statement text, so a count of zero means nothing was attempted.
            let! queried = source.Query(ctx, "SELECT 1")
            Expect.isError queried "no credential is stored"
            Expect.equal (reads ()) 1 "`Query` asked for it"
        }
    ]

let private transportTests =
    testList "the Data API parameter the refusal rests on" [
        test "a SqlParameter is a name and a required, non-empty value" {
            let properties = typeof<SqlParameter>.GetProperties()

            Expect.equal
                (properties |> Array.map _.Name |> Set.ofArray)
                (Set.ofList [ "Name"; "Value" ])
                "no null flag and no type; if the SDK gained one, revisit the README's decision not to bind"

            let value = properties |> Array.find (fun p -> p.Name = "Value")
            Expect.equal value.PropertyType typeof<string> "the value is text"

            let constraints =
                value.GetCustomAttributesData()
                |> Seq.collect _.NamedArguments
                |> Seq.map (fun a -> a.MemberName, string a.TypedValue.Value)
                |> Set.ofSeq

            Expect.equal
                constraints
                (Set.ofList [ "Required", "True"; "Min", "1" ])
                "required and at least one character; if that changed, revisit the README's decision not to bind"
        }
    ]

[<Tests>]
let tests =
    testList "ToolUp.DataSources.Redshift — bound statements" [
        IDataSourceContract.capabilityLaws "RedshiftDataSource" RedshiftDataSource.createWithDefaultCredentials
        refusalTests
        transportTests
    ]