# Phase 1292 — the GitHub provider accepts only tokens issued to this deployment

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Who this is for:** deployments composing `ToolUp.AuthProviders.GitHub`. **Breaking:** the provider now needs
the OAuth app's client id and the deployment's `ISecretStore`, and refuses every GitHub token that was not
issued to that app, personal access tokens included.

## What changes

1. **A token is checked against this deployment's app before `/user` is trusted.** `GET /user` answers for any
   token GitHub minted, whichever app it was minted for, so the operator of another GitHub app the user signed
   into, or anyone holding a leaked token, could sign in as that user. The provider now first calls GitHub's
   check-token endpoint (`POST {ApiBaseUrl}/applications/{client_id}/token`), authenticated with the app's
   client id and secret, and refuses the token unless GitHub confirms it was issued to that app
   (`credential_not_recognised`). This holds for a bearer header and a cookie alike.
2. **The client secret comes from `ISecretStore`**, under the reserved `_platform` scope, by
   `GitHubAuthConfig.ClientSecretKey` (default `github-client-secret`, the key the sign-in leg's
   `exchangeCode` already reads). It is read per check, so a rotated secret flows through. A missing secret
   refuses every token (`credential_issuer_unavailable`) with an error naming the key.
3. **Caching.** A confirmed binding is cached with the identity for `CacheTtlSeconds` (default 300 seconds),
   keyed by a hash of the token; a refusal is never cached.
4. **Surface.** `GitHubAuthConfig` gains `ClientId` (required; an empty value is refused when the provider is
   built) and `ClientSecretKey`. Every builder takes the secret store before the config: `fromConfig logger
   secretStore config`, `fromConfigWith httpClient logger secretStore config`, `fromConfigMetered logger
   metrics secretStore config`, `fromConfigWithMetrics httpClient logger metrics secretStore config`;
   `fromEnv logger secretStore clientId` and `fromEnvMetered logger metrics secretStore clientId`. New:
   `GitHubAuthProvider.clientSecretValidator`, `GitHubApi.checkToken`, `GitHubAuthConfig.readClientSecret`.

## Do this

```diff
-let auth = GitHubAuthProvider.fromConfig (Some logger) { GitHubAuthConfig.defaults with AllowedOrgs = [ "my-org" ] }
+let config = { GitHubAuthConfig.defaults with ClientId = "<your OAuth app client id>"; AllowedOrgs = [ "my-org" ] }
+let auth = GitHubAuthProvider.fromConfig (Some logger) secretStore config
```

Store the client secret if the deployment does not already (`secretStore.SetSecret("_platform",
"github-client-secret", "<secret>")`), and register the preflight so a deployment without it refuses to start,
naming the key:

```fsharp skip=fragment
ServerApp.withConfigValidator (GitHubAuthProvider.clientSecretValidator secretStore config)
```

**Machine callers** that presented a personal access token are refused from now on. Give them a service
account instead ([`docs/platform/agent-hosting.md`](../platform/agent-hosting.md#1-enable-service-accounts)):
a named, scoped, revocable identity that mints its own bearer tokens.
