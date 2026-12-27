# Route census

What a full forge composition serves over HTTP, where each route's gate comes from, and which routes a route table
held as data could not express. The census has one generated part and one part read from source.

**Generated.** [`composition-baselines/route-census-baseline.json`](../../composition-baselines/route-census-baseline.json)
holds the authorization surface of a composition with every forge module that declares a route requirement, every
served remoting contract in a forge assembly, and the in-handler gate declarations, in the canonical form of the
composition baseline. `RouteCensusTests` fails when a registration appears that the file does not list. The one
command that regenerates it:

```powershell
$env:TOOLUP_APPROVE = "composition"; dotnet run --project src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj -- --filter-test-list "route census"; Remove-Item Env:TOOLUP_APPROVE
```

**Read from source at `07728e422`.** Everything else on this page: the tables below were read from
`ConfigurePipeline.fs`, `BuildRouteHandlers.fs` and every handler they reach, by following each `route`, `routef`,
`subRoute`, `UseMiddleware` and `MapHealthChecks` call to its handler and reading the handler for a gate.

## What the surface sees, and what it cannot

`AuthorizationSurface` builds its entries from four declarations: a module's route prefixes under its default
requirement, its exact (method, path) requirements, the attribute on each method of a served remoting contract, and
the AI tools and event-triggered jobs a module registers. It cannot see:

- a path matched inside a Giraffe handler closure, which is every route in the table below except remoting;
- a path a middleware answers with no registration: static files, prerendered pages, the SPA fallback, health;
- the SDK's own requirement table, which `SurfaceEnforcementMiddleware` resolves against (the CSRF token, the two SSE
  streams, the team-membership overrides and the anonymous-deployment catch-all). The census adds it as the component
  `_platform.sdk-built-in`;
- a route that exists only under a setting, unless the census composes that setting.

Two disagreements between the attribute layer and enforcement are visible in the baseline. 104 remoting methods carry
the allow-anonymous attribute, but in an authenticated deployment the `/api` fallback still requires a user or team,
so only an anonymous deployment serves them to anonymous callers. Two `TeamApi` methods and both `IPublicFormApi`
methods are declared more openly by attribute than by the requirement table, and the table wins.

## Gate sources

| Code | Gate source |
|---|---|
| T | the surface requirement table (`SurfaceEnforcementMiddleware`: exact path, then longest prefix, then a user or team) |
| P | a prefix middleware |
| W | a per-handler wrapper (the remoting dispatcher's per-method authorization, a site gate) |
| H | a check in the handler body |
| D | none, by a design the source states |
| N | none found |

Only `/api` paths are enforced by the requirement table; `/dev`, `/health`, `/metrics` and page paths are not.

## Routes served

| # | Method and path family | Mounted when | Gate | Pattern fit |
|---:|---|---|---|---|
| 1 | GET any file under the web root | always | D (public assets) | no: a filesystem lookup |
| 2 | GET a prerendered page | prerendered output exists | D | no: a filesystem lookup |
| 3 | GET any extension-less non-API path (SPA fallback) | `PublicPath` exists | D | fallback; see 47 |
| 4 | GET `/health`, `/ready` | always | D | yes |
| 5 | GET `/metrics` | `Observability.MetricsEndpoint` | D (network layer) | yes |
| 6 | GET `/version` | build identity is composed | D | yes |
| 7 | POST `/api/<contract>/<method>`, and a contract's own route builder | the contract is mounted | T, W; H for the 32 declared in-handler gates | yes |
| 8 | POST `/api/<contract>/<method>/status`, `/progress` | the method is long-running | T, W (open work: the companions bypass per-method authorization) | yes |
| 9 | POST `/api/_batch` | remoting batching is composed | T (open work: the batch bypasses per-method authorization) | yes |
| 10 | GET `/api/notifications` | notifications are on | T (public, query-parameter token), H | yes |
| 11 | GET `/api/ai/events` | the AI tier | T (public, query-parameter token), H | yes |
| 12 | GET `/api/live-sessions/<id>` | live sessions | T, H | yes, once its prefix match is a capture |
| 13 | GET `/api/csrf-token` | always | T (public) | yes |
| 14 | `/api/auth/session` | `SecurityPosture.AuthCookieIssuance` | T, H | yes |
| 15 | `/api/_internal/smoke` | `SmokeTest` | T, H (shared token) | yes |
| 16 | `/api/oauth/<provider>/authorize`, `/callback`; `/api/oauth1a/<provider>/start`, `/callback` | OAuth ingestion | T, H (state) | yes |
| 17 | `/api/observability/datadog/*`, `/api/observability/{sources,logs,metrics,alerts}` | observability readback | T, H | yes |
| 18 | `/api/_platform/admin/*`, `/api/_platform/tenants/*`, `/api/_platform/users/<id>/premium` | always | T, P (platform admin) | yes |
| 19 | GET `/api/_platform/users/me/premium-status` | always | T | yes, if a literal outranks a capture |
| 20 | POST `/api/_platform/telemetry`, `/consent`, `/ads/impression`, `/ads/click` | always | T | yes |
| 21 | `/api/_platform/encryption/destroy-scope-key/<scope>` | encryption at rest | T, H | yes |
| 22 | `/api/_pages/<layer>/<page>` | the page document store | T, H (layer) | yes |
| 23 | `/api/_facts/page-requests` | page requests | T | yes |
| 24 | POST `/api/assets/upload` | the asset store | T | yes |
| 25 | GET `/api/media/stream/<id>`, `/api/media/hls/<id>/<segment>`, `/api/media/hls-key/<id>`; POST `/api/media/beacon` | the media library | T, H (scope) | yes |
| 26 | POST `/api/ai/tool-result`, `/consent`, `/tool-approval`, `/cancel/<id>`, the fast-path beacons, `/conversation/export-audit`, `/ui-decode-error` | the AI tier | T, H | yes |
| 27 | `/api/passkey/register/*`, `/api/passkey/assert/*` | passkeys | T | yes |
| 28 | POST `/api/public/forms/*` | Forms | T (claim bearer) | yes |
| 29 | GET `/dev/*`: inspect, version, bundle, auth-denials, the AI, RAG and knowledge-base diagnostics | `EnableDevEndpoints` | D (the flag; outside the table by design) | yes |
| 30 | GET `/health/rag` | the RAG tier | D (aggregate counters only) | yes |
| 31 | `/scim/v2/*` | SCIM | H (bearer) | yes |
| 32 | `/peer/v1/capabilities[/profile]`, POST `/peer/v1/<method>`, `/peer/v1/<method>/jobs/<id>` | the peer host | H (bearer); P when peer prefixes are set | yes |
| 33 | POST `/webhooks/<provider>` | a webhook receiver | H (signature) | yes, if a literal outranks a capture |
| 34 | GET `/media/signed/<id>` | signed media | H (signature) | yes |
| 35 | POST `/_platform/external-compute/callback` | `ExternalCompute` | H (shared secret) | yes |
| 36 | POST `/_platform/evidence-pack` | mounted by the consumer | H (platform configuration right) | yes |
| 37 | GET `/_platform/signing-key/<id>` | mounted by the consumer | D (a public key) | yes |
| 38 | the OIDC sign-in and callback paths | OIDC sign-in | D (before authentication); H (state) | yes |
| 39 | POST the MCP route (`/mcp` by default) | the MCP host | H (bearer) | yes |
| 40 | GET `/preview` | public rendering | H (share token) | yes |
| 41 | GET `/sitemap.xml`, `/sitemap-<n>.xml` | public rendering | D (public pages only) | no: `/sitemap-<n>.xml` captures inside a segment |
| 42 | GET the feed paths (`/feed.atom` by default) | a feed | D (public pages only) | yes |
| 43 | GET `/search` | semantic search | H (retrieval scope) | yes |
| 44 | GET `/search-index.json` | the search index | D (public pages only) | yes |
| 45 | GET `/<key>.txt` | IndexNow | D (the key file) | no: a capture with a suffix |
| 46 | a redirect's source path | redirects | D | yes, a literal per redirect |
| 47 | GET `/<slug>?format=…` | public rendering | H, gated here: only a published public page exports | no: dispatch on a query parameter, ahead of the page catch-all |
| 48 | GET `/<slug…>` (the public page) | public rendering | H (audience gate), W (site gate) | no: a second fallback beside 3, so order decides |
| 49 | a hosted tree's page routes | a hosted multi-page module | H (audience gate) | yes |

## The counts

| Count | Value | Rows |
|---|---:|---|
| Route families outside `/api` | 27 | 1–6, 29–49 |
| Route families gated in a handler body | 25 | 7, 10–12, 14–17, 21, 22, 25, 26, 31–36, 38–40, 43, 47–49; inside 7, the 32 remoting methods with a declared in-handler gate |
| Routes with no gate found | 1 | 47, gated here |
| Route families that exist only under a server setting | 7 | 3 `PublicPath`, 5 `Observability.MetricsEndpoint`, 10 notifications, 14 `SecurityPosture.AuthCookieIssuance`, 15 `SmokeTest`, 29 `EnableDevEndpoints`, 35 `ExternalCompute` |

A further 35 families exist only when the module, tier or builder in their "Mounted when" column is composed; only
rows 1, 4, 7, 13 and 18–20 are mounted by every composition. `PeerRoutePrefixes` adds a prefix middleware to row 32
rather than a route.

## Routes the pattern language cannot express

Literal segments, typed captures, at most one trailing capture, one fallback, no regular expression and no
dependence on registration order:

| Row | Route | Reason |
|---:|---|---|
| 1 | static files | answered by a filesystem lookup, not a pattern |
| 2 | prerendered pages | answered by a filesystem lookup, not a pattern |
| 41 | `/sitemap-<n>.xml` | the capture shares its segment with a literal prefix and suffix |
| 45 | `/<key>.txt` | the capture shares its segment with a suffix |
| 47 | `/<slug>?format=…` | dispatches on a query parameter on the page path and must run before the page handler |
| 3, 48 | the SPA fallback and the public page | two fallbacks; which one answers depends on order |

## Routes with no gate

| Row | Route | Outcome |
|---:|---|---|
| 47 | `GET /<slug>?format=…` | gated here: the export read the page without its audience or publish state and served it to any caller; it now exports only a published public page and declines every other, which the page handler answers with its audience gate. Test: `route census / an export serves only a page anyone may read`. |
| 8, 9 | the long-running companions and the batch route | gated by the table, but they bypass per-method authorization; open work. |
| 18 | the platform-admin prefixes | matched as a raw string prefix, not by whole segments; open work. |
