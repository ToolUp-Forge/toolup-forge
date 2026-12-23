# Gated SSR — authenticated, tenant-scoped & audience-targeted pages

`ToolUp.PublicRendering` serves anonymous public content by default. Phase 86 adds a per-page **audience** so the same SSR engine can power an authenticated intranet CMS or a per-client analytics portal, with structural tenant isolation (GP 4). This guide covers the two main patterns.

Audience is opt-in: a page that declares no `audience:` is `Public` and served exactly as before (GP 11).

## The audience model

```fsharp
type PageAudience =
    | Public                              // anonymous-visible (default)
    | Authenticated                       // any signed-in principal
    | ScopeGated of roles: string list    // holds one of the named roles
    | ClientGated of relationship: string // the principal whose scope == relationship
```

Set it from frontmatter:

| Frontmatter | Audience |
|---|---|
| (absent) / `audience: public` | `Public` |
| `audience: authenticated` | `Authenticated` |
| `audience: scope:editor,admin` | `ScopeGated ["editor"; "admin"]` |
| `audience: client:acme` | `ClientGated "acme"` |

The handler runs `AudienceGate.evaluate` against the request's `AccessContext`. The SDK's `ScopeResolutionMiddleware` resolves the principal on page routes exactly as it does for `/api` calls: the configured `IAuthProvider` reads whatever credentials it reads (a bearer token, a session cookie), and the subject resolver turns the result into the request's subject. A request whose principal was not resolved, for any reason, is anonymous.

- `Public` serves unchanged.
- `Authenticated` is `401` to an anonymous caller, including one that presented an invalid or expired credential.
- `ScopeGated roles` is `401` to an anonymous caller and `403` to a principal that holds none of the named roles. A principal holds a role when its `ModulePermissions` has an entry of that name with at least one permission, **or** its identity provider asserted it (`AccessContext.TokenRoles` — see [readers governed by the identity provider's groups](#readers-governed-by-the-identity-providers-groups)). **A principal with no configured permissions and no asserted role holds no role.** This differs from module access, where an empty permission map means unrestricted (GP 11): a page that names its roles has been restricted by its author. `ScopeGated []` admits any signed-in principal.
- `ClientGated relationship` is `401` to an anonymous caller and `403` unless the relationship is one of the principal's own scope ids (its user id, its active team id, or its resolved config scope).

Platform admins bypass the role / relationship gates. Non-`Public` pages are excluded from `sitemap.xml`, Atom feeds, and static export.

What a deployment's surfaces admit decides who can be signed in at all. On a deployment whose only surface is anonymous, every request resolves to an anonymous session, whatever credential it carries, so every gated page is `401`. Serve gated pages from a deployment with an authenticated surface (`individual`, `team`, or a mix with `anonymous`). Roles come from team permissions (or a service account's declared set), or from the identity provider's role and group claims when the deployment maps them; without a claim mapping, a `ScopeGated` page needs a team surface to be readable by anyone but a platform admin.

## Pattern 1 — media-agency intranet (authenticated, per-team content)

A team-private handbook or dashboard. Mark pages `authenticated` (any member) or `scope:<role>` (role-restricted), and store team-private pages in the per-tenant overlay so each team sees only its own.

```fsharp
// File-backed page, visible to any signed-in member:
//   pages/handbook.md  →  ---\naudience: authenticated\n---
//
// A role-restricted editorial page:
//   pages/style-guide.md  →  ---\naudience: scope:editor\n---

open ToolUp.PublicRendering

ServerApp.empty
|> ServerApp.withConfig config            // auth + scope resolver already configured
|> PublicRenderingCompose.withPublicRendering (
    PublicRenderingOptions.create () |> PublicRenderingOptions.withLayout (LayoutName "page") pageLayout
)
|> ServerApp.run
```

Tenant-private runtime-authored pages go through the `IEntityStore<PublicPage>` overlay under the **author's own scope** — a team-A member writing `dashboard` stores it under `team-A`, and only a team-A principal resolves it. Team B requesting `dashboard` never sees team A's page (structural isolation, GP 4).

## Pattern 2 — client-view analytics portal (per-client gated pages)

A page per client showing *that client's* analytics. Model it as a `ClientGated` page whose body is a [`NarrativeFromData`](dynamic-ssr.md) projection driven by the viewing principal's scope, cached per-client via [Phase 84](84-ssr-render-cache.md).

```fsharp
// A content source claiming /portal/{client}, gated to that client.
let clientPortal =
    ContentSource.ofRoute "portal/{client}" (fun captures ctx -> async {
        // ctx is the resolved AccessContext — pull THIS principal's analytics.
        let! doc = buildClientNarrative ctx
        return Some (Narrative doc)
    })
```

Make the rendered page `ClientGated "<client>"` (via frontmatter on a file page, or by writing the page through the overlay with the audience set) so only the matching client — and platform admins — can load it. Because the render cache keys by scope and stores the audience, the expensive projection runs once per client per TTL window, and the gate still runs on every cache hit.

## Readers governed by the identity provider's groups

A report restricted to named groups in an organisation's directory — readable by exactly those people, who need not be app users or team members — is a `ScopeGated` page whose roles come from the token. Three pieces, all opt-in (GP 11):

1. **Map the claims.** `AuthConfig.ClaimMapping.RolesClaim` / `GroupsClaim` name the token's role and group claims (`ClaimMapping.directoryRoles` names the conventional `roles` and `groups`; for an env-composed deployment, `TOOLUP_OIDC_ROLES_CLAIM` / `TOOLUP_OIDC_GROUPS_CLAIM`). Their values become **directory roles** (`AuthenticatedUser.DirectoryRoles`), and the scoped `AccessContext` carries them as `TokenRoles` for a signed-in principal. `GroupAliases` renames a group's object id to the name a page uses. Module RBAC is not affected: a directory role grants page access, never a module permission.
   **A directory role gates pages and nothing else (Phase 993).** It does not satisfy `[<RequiresRole "…">]` on any API method, so whoever administers the directory decides who *reads* the reports without being able to grant *API privilege* by naming a role or group. A deployment that deliberately wants a directory role to be an API role too names it in `ClaimMapping.ApiRoleGrants` (`Set [ "report-publisher" ]`; env: `TOOLUP_OIDC_API_ROLE_GRANTS=report-publisher`), matched after `GroupAliases` — an aliased group is granted by its alias, never by its raw object id. The allow-list is empty by default. A blank or whitespace-bearing entry, or `PlatformAdmin` (resolved server-side from `IPlatformAdminStore`, never from a token), refuses startup.
2. **Optionally gate admission.** `AllowedTenants` (with `TenantIdClaim`) and `RequiredRoles` refuse a token at authentication — `401` — when its tenant is not listed or it holds none of the roles, so a multi-tenant app registration admits only the organisation you mean.
3. **Let a cold link sign in.** `OidcSsrSignIn.withInteractiveSignIn` mounts a server-side authorization-code sign-in (PKCE, `state`, nonce) and registers an `InteractiveSignIn`, so a browser that opens a gated page with no credential is redirected to sign in and returned to the page, instead of seeing a bare `401`. A signed-in principal the deployment serves no subject shape for (a member with no team, under team-only surfaces) is answered `403` rather than redirected: its token is valid, so another sign-in would only return it to the same refusal.

### Worked example — Microsoft Entra app roles

In the Entra admin centre, on the app registration, define an app role (value `finance-reader`) and assign it to the security group whose members should read the reports; add `https://reports.example.com/auth/callback` as a web redirect URI. Entra then emits `roles: ["finance-reader"]` in the id_token of every member — and of nobody else. Granting or removing access is a change to the group in the directory; it takes effect on the reader's next sign-in, with no change to the app.

```fsharp
open ToolUp.Platform
open ToolUp.AuthProviders

// Placeholder ids — use your tenant id and the app registration's client id.
let tenantId = "00000000-0000-0000-0000-000000000000"
let clientId = "11111111-1111-1111-1111-111111111111"
let issuer = $"https://login.microsoftonline.com/{tenantId}/v2.0"

let authConfig: AuthConfig = {
    Issuer = Some issuer
    Audience = Some clientId // the id_token's audience is the client id
    KeySource = JwksDiscovery issuer
    TokenLocation = BearerOrCookie AuthSession.CookieName
    ClockSkewSeconds = None
    AcceptedAlgorithms = None
    PreferOidWhenPresent = None
    ClaimMapping =
        Some {
            ClaimMapping.directoryRoles with
                UserIdClaim = Some "oid"
                TenantIdClaim = Some "tid"
                AllowedTenants = [ tenantId ]
        }
}

let signIn =
    OidcSsrSignIn.defaults
        $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/authorize"
        $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token"
        clientId
        "https://reports.example.com/auth/callback"

ServerApp.empty
|> ServerApp.withAuth (OidcAuthProvider.fromConfig None authConfig)
|> OidcSsrSignIn.withInteractiveSignIn (new System.Net.Http.HttpClient()) signIn // before the page catch-all
|> PublicRenderingCompose.withPublicRendering (PublicRenderingOptions.create () |> PublicRenderingOptions.withLayout (LayoutName "page") pageLayout)
|> ServerApp.run

// pages/q3-results.md  →  ---\naudience: scope:finance-reader\n---
```

A confidential client sets `ClientSecret = Some <secret from your secret store>` on the sign-in configuration; a public client relies on PKCE alone.

**Groups instead of app roles.** Map `GroupsClaim` (configure the app registration to emit the `groups` claim) and alias the group's object id to the name the page uses: `GroupAliases = Map [ "<group object id>", "finance-reader" ]`. Prefer app roles where you can, or emit only the groups assigned to the application: a user in more groups than fit in a token gets an **overage** (`_claim_names` instead of `groups`), and the provider rejects such a token rather than read it as "no groups" — the SDK does not call the directory to resolve it.

### What the sign-in does, and what it refuses

- `GET /auth/sign-in?returnUrl=…` seals `state`, a nonce, a PKCE verifier and the return URL into a short-lived DataProtection cookie and redirects to the authorization endpoint. A return URL that is not a local path becomes `/`.
- `GET /auth/callback` checks `state`, exchanges the code, validates the token through the registered `IAuthProvider` (the same rules as every later request — claim mapping and admission gate included), checks the nonce, sets the session cookie the provider reads and redirects back.
- The session cookie is `HttpOnly`, `SameSite=Lax` and `Secure` on HTTPS. **Lax rather than the SPA flow's Strict is the point**: the reader arrives by a cross-site navigation (a link in an email), which a `Strict` cookie is withheld from. `Lax` is still withheld from cross-site sub-requests and `POST`s, and mutating `/api` calls stay behind the CSRF middleware.
- **The session cookie expires with its token (Phase 1047).** Its `Max-Age` is the token's remaining life, so the browser drops it when the token expires instead of presenting an expired credential, and a gated page then sends the reader to sign in again. A token whose `exp` has already passed when the callback runs ends on an error page with no cookie.
- **It shares its name with the SPA's cookie, and the SPA can replace it (Phase 1047).** The cookie is `toolup-auth-token` by default, the name the SPA writes and the event streams read. A browser never lets script replace an `HttpOnly` cookie, so when the SPA signs in after the server did, its own write is dropped. The SDK client notices that and sends its token to `POST /api/auth/session`, which validates it and writes it `HttpOnly`. Whichever sign-in happened last then holds the cookie, and the event streams (`/api/notifications`, `/api/ai/events`) stay authenticated for as long as REST does. Composing the interactive sign-in therefore also mounts `POST` / `DELETE /api/auth/session` whenever `CookieName` is the SDK's. Both routes are behind the CSRF middleware like any other mutating `/api` call. Signing out of the SPA clears the server-held cookie through `DELETE`. Migration note: [`docs/migrations/1047-stream-auth-both-sign-ins.md`](../migrations/1047-stream-auth-both-sign-ins.md).
- Only a credential-less browser navigation (`GET` / `HEAD` accepting `text/html`) is redirected; an API-style fetch keeps the `401`. A signed-in reader who lacks the role gets `403`, never a redirect, so a sign-in cannot loop. A forged or expired `state`, an IdP error, a failed exchange, a refused token or a nonce mismatch ends on an error page with no session cookie.

### Offering a different account

An identity provider that still holds a session signs its reader in again without asking. A reader who arrives signed in with the wrong account is therefore never asked which one to use, and a refusal leaves them there. A deployment can offer the choice:

```fsharp
open ToolUp.AuthProviders

let signInPages =
    OidcSsrSignIn.SignInPage.defaults
    |> OidcSsrSignIn.SignInPage.withStylesheet "/theme.css" // optional
    |> OidcSsrSignIn.SignInPage.withAccountChoice "Use a different account" [ "prompt", "select_account" ]

ServerApp.empty
|> ServerApp.withConfig config
|> ServerApp.withAuth authProvider
|> OidcSsrSignIn.withInteractiveSignInPage signInPages (new System.Net.Http.HttpClient()) signIn
|> PublicRenderingCompose.withPublicRendering (PublicRenderingOptions.create () |> PublicRenderingOptions.withLayout (LayoutName "page") pageLayout)
|> ServerApp.run
```

The label is the second link's text. The parameters are added to the authorize request when it is taken: `prompt=select_account` is one Microsoft Entra and Google read; use your provider's own where it differs. It is off by default, and without it every response below is the one in the first column.

| Response | Without the setting | With it |
|---|---|---|
| `GET /auth/sign-in?returnUrl=…` | `302` to the identity provider | `200`: a page with "Sign in" and the second choice. No state is sealed until one is taken |
| "Try again" on the failure page | starts the same sign-in | opens the choice page |
| `403` to a signed-in reader's browser navigation | bare text | `403`: a page with a link, under the same label, to the choice page |
| `403` to any other request | bare text | bare text |

- **A request picks a choice, never a parameter.** The link carries a fixed marker, and the authorize parameters come from the composition alone. Nothing in the query string reaches the identity provider.
- **A declaration that could not work stops the boot.** `withAccountChoice` throws `ArgumentException` for a blank label, no parameters, a parameter with no name or value, a name given twice, and a name the sign-in sends itself (`state`, `nonce`, `redirect_uri` and the rest); the routes throw it for a name `AuthorizationEndpoint` already carries.
- **The `403` is never a redirect**, so a reader no account admits does not loop.
- **Both pages need no JavaScript**, are `no-store` and `noindex`, and take `withStylesheet`. Their class hooks are `signin-choice` (`-reason`, `-primary`, `-other`) and `signin-refused` (`-reason`, `-other`), beside the failure page's `signin-failure`.
- **It changes the account this site uses, not the identity provider's session.** The new session cookie replaces the old one; nobody is signed out at the provider.

A composition that mounts the routes itself passes the same `SignInPage` to `OidcSsrSignIn.registerWithPage` and `OidcSsrSignIn.routesWithPage`. Migration note: [`docs/migrations/1777-gated-page-account-choice.md`](../migrations/1777-gated-page-account-choice.md).

## Readers outside the app — a publication audience

A `ScopeGated` page read through a directory role still treats the reader as an app user. It signs them in as an individual user, who reaches every `/api` route that declares nothing narrower (see the security notes), and the page reads the *reader's* scope. A **publication audience** is for readers who need not be app users: a client's board, an external group, readers of one team's reports (Phase 996). A reader may also be an app user: a user who holds a reader role reads the page and keeps the rest of its access, while a reader admitted only by the publication is confined to it, as below.

1. **Name who the app's users are, then who the readers are.** `ClaimMapping.RequiredRoles` is the member rule. `ClaimMapping.PublicationReaders` names directory roles, matched after `GroupAliases` so the group's object id stays in configuration. A token the member rule refuses but a reader role admits is admitted as a **publication reader** (`AuthenticatedUser.Admission = PublicationReader`). The provider refuses to build with readers and no member rule.
2. **Publish the page to them.** `PageAudience.Publication { Readers = [ "report-readers" ]; PublishingScope = "team-<id>" }`, or `audience: publication:team-<id>:report-readers` in frontmatter. Only a holder of a named reader role is admitted. App members, team members and platform admins outside the group get `403`.
3. **Read the publishing scope, not the reader's.** Build the page body from `PublicationRead.latestNarrativeIn services publishing audience slug tag access acceptLanguage`, where `publishing` is the resolved publishing scope the disclosure check runs in (`ResolvedScope option`; `FactPublication.declaredPrincipal` resolves it from the principal bound to the scope). It reads the latest narrative a run tagged `tag` in `PublishingScope` once the audience admits the reader, wording its notes in the locale `acceptLanguage` (the request's `Accept-Language` header, `None` for the deployment's default locale) resolves to. Every citation the narrative carries is judged at `FactNarrativePublication` with the reader as the principal, and the narrative is served as `PublicationNarrative.Served(id, document, withheld)` under [the one withholding rule](grounded-narratives.md#one-withholding-rule-at-every-door), which says what a citation that is not cleared, an absent gate and an unresolved `publishing` scope each serve. Every outcome is audited, and a read that withheld something is told apart from one that withheld nothing. Migrations: [`docs/migrations/1644-published-pages-judge-every-citation-kind.md`](../migrations/1644-published-pages-judge-every-citation-kind.md), [`docs/migrations/1674-published-pages-withhold-and-name.md`](../migrations/1674-published-pages-withhold-and-name.md).

A publication reader gets `403` on every `/api` route — since Phase 1002 including routes open to anonymous callers. It resolves to its own subject (`Subject.PublicationReader`) under every Surfaces list, so a team-only deployment serves its readers, and it holds no scope of its own; its sign-in is audited as `PublicationReaderSignedIn` under `_platform`. It also gets `403` on every page except `Public` pages and its own publications, and on search. Every decision on a publication page, and every page decision for a reader, is written to the event store under the publishing scope (source module `_publication`): the reader, the scope and the page. The sign-in is the same `OidcSsrSignIn.withInteractiveSignIn`. Migration and the full contract: [`docs/migrations/996-publication-audience.md`](../migrations/996-publication-audience.md).

Since Phase 1107 a reader does not have to come from the directory. An Owner or Admin of the publishing team can grant a reader role to a principal from the team manager's **Publication readers** panel, choosing one of the roles the team's publications declare. The `Publication` page admits on that grant exactly as on a directory role, for that team's publications only. A principal the member rule refuses who holds a grant signs in as a publication reader, confined as above, and a revocation takes effect at its next request. Grant model, wiring and rollback: [`docs/migrations/1107-publication-readers-granted-in-platform.md`](../migrations/1107-publication-readers-granted-in-platform.md).

A passage the narrative cites from a knowledge collection is judged for the reader like any other citation. A reader admitted only by the publication sees a passage of a `Public` collection, and of an `Authenticated` one only when the deployment named it with `AICompose.withCitedTo collectionId [ { PublishingScope = "team-<id>"; Role = "report-readers" } ]` and the reader holds that role for the page's publishing scope; any other passage is withheld and named. Naming a reader admits it to no retrieval, listing, opening or search of the collection: it keeps its `403` on every `/api` route. A user of the app is judged by the collection's own audience. The start is refused when a named collection is not declared, is not `Authenticated`, holds the users' uploads, or names a reader twice. Migration: [`docs/migrations/1741-a-collection-names-the-publication-readers-who-may-see-it-cited.md`](../migrations/1741-a-collection-names-the-publication-readers-who-may-see-it-cited.md).

## Worked example — gated reports beside a RAG team app

A team app that computes with AI and retrieval can publish what it computes, to an audience, from the same
deployment. `RAGCompose.withRAG` and `PublicRenderingCompose.withPublicRendering` are both
`ServerApp -> ServerApp`, so they stack on one pipeline, and the gated pages are judged against the same
`AccessContext` the team app's `/api` calls resolve: the same identity provider, the same team roles, the same
token roles.

```fsharp
open ToolUp.Platform
open ToolUp.PublicRendering
open ToolUp.RAG
open ToolUp.RAG.RAGCompose

ServerApp.empty
|> ServerApp.withConfig config            // team surface, PublicPath = the client bundle, PublicRendering enabled
|> ServerApp.withAuth authProvider        // one identity provider for the app and the pages
|> RAGCompose.withRAG (RagOptions.create factory providerProfile embedder |> RagOptions.withTopK 8)
|> ToolUp.AuthProviders.OidcSsrSignIn.withInteractiveSignIn (new System.Net.Http.HttpClient()) signIn
|> PublicRenderingCompose.withPublicRendering (PublicRenderingOptions.create () |> PublicRenderingOptions.withLayout (LayoutName "page") pageLayout)
|> ServerApp.run                          // the combined pipeline ends here

// pages/q3-results.md  →  ---\naudience: scope:finance-reader\n---
```

**End the pipeline in `ServerApp.run`.** Use the `with*` composers for every companion and call
`ServerApp.run` once, last. RAG's settings live on the `RagOptions` record `withRAG` takes and public
rendering's on the `PublicRenderingOptions` record `withPublicRendering` takes; the deployment's base
configuration (`withConfig`, `withAuth`, `withStorage`) stays on the `ServerApp` pipeline, and because each
companion is composed when the deployment resolves, those builders reach it whichever side of `withRAG` or
`withPublicRendering` they sit.

How the routes divide on that pipeline:

| Request | Answered by |
|---|---|
| a static file under `PublicPath` (`/main.js`, `/logo.svg`) | static files, unchanged |
| `/api/*` — the platform's APIs and the AI / RAG endpoints `withRAG` mounts | the router; never the SPA shell |
| a content slug (`/about`, `/q3-results`) | the SSR page handler, gated by its `audience:` |
| `/sitemap.xml`, feeds, `/auth/sign-in`, `/auth/callback` | the router |
| an extensionless path no route claims (`/workspace/reports`) | the SPA shell (`PublicPath/index.html`) |

The shell is the last resort: composing either layer — PublicRendering, or the interactive sign-in
(`OidcSsrSignIn.withInteractiveSignIn` / `OidcSsrSignIn.register`) — registers `SpaFallbackPrecedence.RouterFirst`,
so the SPA fallback lets the router answer first and serves the shell only to a `GET` nothing answered. A gated page
therefore returns `401` / `403` (or the sign-in redirect) rather than the shell, even with a client bundle
shipped. Releases before 0.24.1 answered every extensionless `GET` with the shell once a bundle was present, so
no SSR page was reachable on such a deployment; see
[the 0.24.1 migration note](../migrations/988-spa-fallback-defers-to-ssr-routes.md). Keep page slugs distinct
from the client router's paths: a slug that names a client route is served by the page handler, not the SPA.

Either layer alone is sufficient, and composing both leaves one registration (`useRouterFirst` is idempotent).
A deployment that composes interactive sign-in without PublicRendering — an SPA that only needs the
server-side sign-in — therefore still reaches `/auth/sign-in` and `/auth/callback` with a client bundle shipped.

PublicRendering's companion guard still holds on this pipeline: a second `withPublicRendering` is refused at
compose time, whichever order it and `withRAG` ran in.

## Security notes

- **The gate is structural, not advisory.** `ClientGated` matches against the principal's *own* resolved scope ids, never a value the caller supplies. A principal cannot request another client's page by guessing the slug.
- **The gate fails closed.** A page route whose principal could not be resolved (no credentials, a credential the provider rejects, a resolver failure) is judged as anonymous, never as signed in. Releases before 0.24.1 did not resolve the principal on page routes; see [the 0.24.1 migration note](../migrations/989-gated-ssr-fails-closed.md).
- **A public page carries no session cookie.** Page routes resolve the principal but are not bound to an anonymous session, so a public page served to an anonymous visitor sets no cookie and stays cacheable by a CDN.
- **A gated response is one principal's.** Every response for a non-`Public` page — the page, a `304`, a refusal or a sign-in redirect — is `Cache-Control: private, no-store` with `Vary: Cookie, Authorization`, so no CDN or browser cache keeps it. The gate runs before a cold miss renders or stores, so a refused request warms nothing, and a render is cached only in its principal's own partition (anonymous requests alone share one). See [the 1509 migration note](../migrations/1509-public-rendering-isolates-non-public-responses.md).
- **Cache hits re-run the gate.** A gated page cached for a scope is still authorization-checked per request using the stored audience, so a member who loses a role (or a different member in the same scope) is correctly denied on the next hit.
- **Nothing gated leaks to crawlers.** Sitemap, feeds, and static export emit only `Public` pages.
- **Without a member rule, every principal the issuer admits is an app user.** A signed-in principal in no team resolves to an individual-user subject, and the default `/api` route requirement (`userOrTeam`) admits it, team creation's route included. If your identity provider serves more people than your app's users, set `ClaimMapping.RequiredRoles`. A publication audience requires it, and confines its readers to their publications.
- **A malformed role claim fails closed.** A role or group claim that is not a string or an array of strings, or a group overage, rejects the token (`401`) rather than signing the reader in with no roles.

## See also

- [`docs/migrations/86-gated-ssr.md`](../migrations/86-gated-ssr.md) — the adoption / breaking-change summary.
- [`docs/migrations/989-gated-ssr-fails-closed.md`](../migrations/989-gated-ssr-fails-closed.md) — page routes resolve the principal, and `ScopeGated` requires a held role.
- [`docs/migrations/987-directory-roles-and-ssr-sign-in.md`](../migrations/987-directory-roles-and-ssr-sign-in.md) — `AccessContext.TokenRoles`, the `ClaimMapping` role and admission fields, and interactive sign-in.
- [`docs/migrations/988-spa-fallback-defers-to-ssr-routes.md`](../migrations/988-spa-fallback-defers-to-ssr-routes.md) — SSR pages and the SPA shell on one deployment.
- [`docs/migrations/996-publication-audience.md`](../migrations/996-publication-audience.md) — readers outside the app: `PageAudience.Publication`, `ClaimMapping.PublicationReaders`, confinement and the publication audit.
- [`docs/migrations/1002-publication-reader-subject.md`](../migrations/1002-publication-reader-subject.md) — the reader as its own subject under any Surfaces, with no scope; refused on every `/api` route.
- [Claim mapping](../companions/auth-providers.md) — the identity half of `ClaimMapping`.
- [`docs/platform/dynamic-ssr.md`](dynamic-ssr.md) — data-bound content sources (the body of a `ClientGated` analytics page).
- [`docs/migrations/84-ssr-render-cache.md`](../migrations/84-ssr-render-cache.md) — the render cache gated pages compose with.
