# Phase 1293 — session revocation reads the credential the provider accepted

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Who this is for:** deployments that compose a session registry (`ServerConfig.Stores.SessionRegistry`), and
anyone who wrote their own `IAuthProvider`. **Additive** on the public surface; a behaviour change for
deployments whose provider takes the token from a cookie.

## What changes

1. **The provider that validated a credential stamps it on the request.** `ToolUp.Platform.Auth` gains
   `AcceptedCredential` (`Identity`, `Carrier`), `CredentialCarrier` (`Header name` / `Cookie name`) and
   `AcceptedCredential.stamp` / `ofItems`; `SessionIdentity.accept` builds the stamp from a credential. The stamp holds the token's `jti`, or a SHA-256 of the
   raw value, never the credential. The OIDC and GitHub providers stamp every token they accept, from the
   `Authorization` header, a custom header or the `toolup-auth-token` cookie alike.
2. **`SessionRevocationMiddleware` derives the session from the stamp and from nothing else.** It no longer
   reads the `Authorization` header. A token is one session whether it arrives by header or by cookie; when
   both are present, the one the provider validated is the session. So a revoked token presented as a cookie
   is refused, and a sign-in that keeps its token in the `HttpOnly` cookie is recorded, listed and revocable.
   Session ids are derived exactly as before, so sessions recorded and revoked before the upgrade keep their
   ids and their revocations.
3. **Revocation applies on every route the principal is resolved on**: `/api` calls and their event streams,
   `/dev`, and page routes (SSR pages, the SPA shell, media, the sign-in routes). An anonymous session is still
   recorded on `/api` only. Refusing a session whose token rode a cookie also expires that cookie (`Path=/`),
   so a browser holding a revoked cookie is signed out rather than locked out until the token expires.
4. **Surface.** New in `ToolUp.Platform.Core`: `AcceptedCredential`, `CredentialCarrier` and the
   `AcceptedCredential` module. `SessionRegistry.SessionIdentity` moves out of the registry to a module of its
   own, `ToolUp.Platform.Scope.SessionIdentity` (breaking for a caller that names it through `SessionRegistry`:
   drop the qualifier), so the auth providers can stamp ahead of the registry. New in it: `accept`, `identityOf`,
   `ofAccepted` and `ofAcceptedIdentity`; `ofCredential` and `ofSubject` are unchanged.

## Do this

Nothing, for the OIDC, GitHub, `StaticJwtAuthProvider` and passkey providers: each stamps the token it validated.

A caller that wrote `SessionRegistry.SessionIdentity.<fn>` writes `SessionIdentity.<fn>` (with
`open ToolUp.Platform.Scope`).

**A custom `IAuthProvider`** has sessions recorded and revoked only once it stamps the credential it accepted.
Stamp it after validation succeeds, naming where it came from:

```fsharp skip=fragment
| Ok user ->
    AcceptedCredential.stamp httpCtx.Items (SessionIdentity.accept (CredentialCarrier.Header "Authorization") token)
    return Ok user
```

Stamp only a credential that is one sign-in (a token). A password sent on every request (HTTP `Basic`) is not a
session and is never stamped.
