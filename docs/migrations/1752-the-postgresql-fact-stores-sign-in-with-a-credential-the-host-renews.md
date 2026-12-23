# Migration — Phase 1752: the PostgreSQL fact stores sign in with a credential the host renews

> **Valid as of SDK 0.54.0 and `ToolUp.FactStores.Postgres` 0.40.10.** This page records the release it shipped in; it
> is not rewritten as the API moves.

**Status:** additive. Nothing a host composes today changes. The composition profile moves to `server-app-host` 8.21.

**Affected:** a deployment whose database admits a short-lived credential in place of a stored password; a composition
root that composes `PostgresFactStoreCompose.withPostgresFactStore` or
`PostgresModelledFactStoreCompose.withPostgresModelledFactStore`; a tool that reads `spec/` pinned at 8.20.

## What changes

- **A sign-in for both stores** (`ToolUp.FactStores.Postgres`). `PostgresSignIn.ConnectionString` signs in as the
  connection string says. `PostgresSignIn.RenewedCredential` signs in with a `PostgresRenewedCredential`: the host's
  `Obtain` function, which answers the credential, its `RenewalInterval` and its `FailureInterval`.
- **New builders, each taking the sign-in:** `PostgresFactStore.createWithSignIn`,
  `PostgresModelledFactStore.createWithSignIn`, `PostgresFactStoreCompose.withPostgresFactStoreSignIn` and
  `PostgresModelledFactStoreCompose.withPostgresModelledFactStoreSignIn`. The existing `create` and
  `withPostgres*FactStore` builders are these with `PostgresSignIn.ConnectionString`, and behave as before.
- **A deployment setting selects it.** `TOOLUP_FACT_STORE_SIGN_IN` is `connection-string` (the default) or
  `renewed-credential`; the host refuses to start on any other value. `PostgresSignIn.fromSetting credential` reads it
  through the configuration seam and answers the sign-in, or an `Error` naming the setting.
- **A renewed credential fails closed.** It is used for its renewal interval and never after it. A renewal that fails
  refuses every new connection until an attempt after the failure interval succeeds, and each refusal reports the fixed
  description `PostgresSignIn.CredentialUnavailable`, never the credential or what `Obtain` raised. A connection string
  carrying a password or a password file beside the credential is refused by name before anything is built.
- **The profile.** The environment profile gains `TOOLUP_FACT_STORE_SIGN_IN` and names it as the `relationalStore`
  demand's `carriedBy`. The `FactStoreBackend` and `modelledFacts.backend` bindings name the sign-in builders. No
  composition member, token or refusal class is added: a composition valid at 8.20 is valid at 8.21, byte for byte.

## What to do

Nothing, to keep signing in with a connection string. To sign in with a renewed credential:

```fsharp skip=fragment
let credential: PostgresRenewedCredential = {
    Obtain = fun cancel -> identityClient.GetDatabaseCredentialAsync cancel  // the host's own function
    RenewalInterval = TimeSpan.FromMinutes 30.
    FailureInterval = TimeSpan.FromSeconds 15.
}

match PostgresSignIn.fromSetting credential with
| Ok signIn ->
    app
    |> PostgresFactStoreCompose.withPostgresFactStoreSignIn connectionString signIn PostgresFactStoreOptions.defaults
| Error problem -> failwith problem
```

Remove the password from the connection string, and set `TOOLUP_FACT_STORE_SIGN_IN=renewed-credential` in the
deployments that sign in this way. Set `RenewalInterval` inside the credential's life.

## Not covered

The other PostgreSQL companions (the knowledge, vector, full-text, entity, time-series and graph stores) still sign in
with a connection string only.
