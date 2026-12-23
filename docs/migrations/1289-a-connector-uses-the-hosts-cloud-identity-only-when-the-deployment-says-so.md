# Migration — a connector uses the host's cloud identity only when the deployment says so

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Consumer-facing. This is a behaviour change, not an additive feature.** The `Athena`, `Redshift`, `BigQuery`
and `Synapse` connectors no longer fall back to the server's own cloud identity because a saved source asked for
it. A deployment that relied on the fallback gets a run error naming the opt-in until it composes one.

## What moved

Before, a source built with `create secretStore` ran under the host's identity when:

| Connector | The source |
|---|---|
| `Athena`, `Redshift` | had no credential stored under its `CredentialKey` (an empty key included): the AWS default credential chain |
| `BigQuery` | set `use_default_credentials`: Google application-default credentials |
| `Synapse` | set `auth = aad-default`: `DefaultAzureCredential` |

Any request that could save a data source could therefore run SQL as the server's instance role, workload
identity or managed identity, and keep the result in its own scope. Now `create secretStore` refuses each of these
with `SchemaMismatch`, naming the source and `<Connector>DataSource.createWithAmbientCredentials`, before any
client is built. A stored credential is used exactly as before.

## The consumer edit

Grant the host's identity in the composition, per call, to the sources you declared yourself:

```fsharp skip=fragment
let declaredConfigs = declared.Sources |> List.map (fun d -> d.Source)

let redshift =
    RedshiftDataSource.createWithAmbientCredentials secretStore (fun ctx ->
        declaredConfigs |> List.contains ctx.Config)
```

Comparing the whole config, not the id, keeps a request that saves a look-alike source under the same id refused.
A predicate of `fun _ -> true` restores the old reach for every source and is the edit to avoid.

`createWithDefaultCredentials ()` is unchanged: it has no secret store and grants the host's identity to every
source wired to it, so compose it only where no request can save a source of that `Kind`. `create` keeps its
signature; the surface change is the four added `createWithAmbientCredentials` functions.
