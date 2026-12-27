# ASP.NET Core and Kestrel advisories

An index of the published security advisories for ASP.NET Core and Kestrel on the .NET 10 line, with whether
this repository's pinned versions and configuration are exposed to each and which check answers it. It ends with
what a real Kestrel listener hands a handler for a set of hostile request targets.

**This page is a reading taken on one date. It is not kept current by anything.** A later advisory, or a later
runtime, makes it stale; read the date and the versions below before relying on a row.

## The reading

| | |
|---|---|
| Read on | 2026-12-27 |
| Repository commit read | `07728e422` |
| `global.json` | SDK `10.0.203`, `rollForward: latestFeature` |
| Runtime the SDK pin bundles | `Microsoft.NETCore.App` / `Microsoft.AspNetCore.App` `10.0.7` (SDK `10.0.203`'s bundled runtime) |
| SDK the reading ran on | `10.0.405` (the newest installed feature band `latestFeature` resolves to) |
| Runtime the pin test ran on | `Microsoft.AspNetCore.App` `10.0.16` (the newest installed `10.0` patch; the test host rolls forward to it) |
| ASP.NET Core packages in `Directory.Packages.props` | `Microsoft.AspNetCore.TestHost` `10.0.8` (tests only), `Microsoft.AspNetCore.WebUtilities` `8.0.23` (a row no project references) |
| Everything else ASP.NET Core | the `Microsoft.AspNetCore.App` shared framework, by `FrameworkReference`; no other `Microsoft.AspNetCore.*` package is referenced |

### Sources

| Source | Read with | Result |
|---|---|---|
| The ASP.NET Core repository's published advisories | `gh api repos/dotnet/aspnetcore/security-advisories` | 70 advisories, every one read |
| The GitHub advisory database, NuGet ecosystem | `gh api "/advisories?ecosystem=nuget&per_page=100" --paginate`, filtered to `Microsoft.AspNetCore*`, `*Kestrel*`, `Microsoft.Extensions.Identity*` and `Microsoft.Extensions.Validation` | 112 advisories; every one touching `10.0` is one of the repository's own or a duplicate of one |
| The .NET announcements repository | `gh api "repos/dotnet/announcements/issues?labels=Security&state=all"` | 334 issues; two ASP.NET Core advisories that are not in the repository's list (CVE-2026-133290, CVE-2026-118741) |
| The vendor's security bulletins | `https://api.msrc.microsoft.com/sug/v2.0/en-US/vulnerability`, titles containing `ASP.NET`, released after 2025-09-01; and `affectedProduct` per CVE | 58 CVEs; four titled ASP.NET Core and not in the repository's list (CVE-2026-96233, CVE-2026-109468, CVE-2026-118741, CVE-2026-133290), plus OData and third-party entries |
| CVE records | `https://cveawg.mitre.org/api/cve/<id>` | read for the CVEs found only in the bulletins or the announcements |

Links: <https://github.com/dotnet/aspnetcore/security/advisories>, <https://github.com/advisories?query=ecosystem%3Anuget>,
<https://github.com/dotnet/announcements/issues?q=label%3ASecurity>, <https://msrc.microsoft.com/update-guide>,
<https://www.cve.org/>.

### The scope rule

A row is an advisory Microsoft published for ASP.NET Core or Kestrel (an ASP.NET Core package, the ASP.NET Core
runtime, or a CVE the vendor titles "ASP.NET Core") **whose affected range includes a `10.0` version**, previews and
release candidates included. That admits the advisories that affect the line this repository pins, and the older ones
whose fix the `10.0` line carries from its first release (CVE-2025-55315 affected `10.0.0-rc.1` only). Advisories
that affect only `11.0`, only `8.0` / `9.0`, or a library on its own version line are listed apart at the end, with
the reason each is out.

### How exposure is read

Forge is a set of packages; the runtime a deployment runs on is the deployment's. So each row is read twice:

- **On the runtime the pin test ran on (`10.0.16`)**, every row below is fixed. Forge exposed: **0**.
- **On the oldest runtime forge's pins admit (`10.0.7`)**, the runtime SDK `10.0.203` bundles. Nothing in the
  repository requires a newer one: there is no runtime floor in any project, test or preflight, and the Docker
  templates take the floating `mcr.microsoft.com/dotnet/aspnet:10.0` tag. A row is **exposed** there when its fix
  is later than `10.0.7` and forge's own configuration reaches the affected code. That is the "Exposed" column.

"Not exposed" always names the setting, code or version that makes it so. A feature forge does not register can still
be registered by a consumer's own composition; the column speaks for forge's.

### Kestrel as forge configures it

| Setting | Value in forge | Where |
|---|---|---|
| Server | Kestrel, from `WebApplication.CreateBuilder()` | `ComposeBootstrap.buildHostBuilder` |
| Listen plan | `http://127.0.0.1:<port>` by default; `Kestrel:Endpoints` or `ASPNETCORE_URLS` when configured | `ComposeBootstrap.applyListenPlan` |
| HTTP/1.1 | on | Kestrel default |
| HTTP/2 | Kestrel's default `Http1AndHttp2`: negotiated only over TLS, so the default plain-HTTP listener speaks HTTP/1.1 only (the pin's "HTTP/2 preface in clear" case) | Kestrel default, not overridden |
| HTTP/3 | off: Kestrel enables it only when an endpoint's protocols name it, and forge names none | Kestrel default, not overridden |
| Request body limit | Kestrel's 30,000,000 bytes unless `SecurityPosture.MaxRequestBodyBytes` is set | `ComposeBootstrap.buildHostBuilder` |
| Header limits | Kestrel defaults: request line 8 KB, headers 32 KB in total, 100 headers | not overridden |
| Allowed hosts | not set: the web host's default host filtering admits every host (`*`) | no `AllowedHosts` key anywhere in the repository |
| Forwarded headers | `X-Forwarded-For` and `X-Forwarded-Proto` only, when `TrustForwardedHeaders` is on; which peers are believed is an open phase's | `ConfigurePipeline.buildForwardedHeadersOptions` |
| Multipart and form reading | `ReadFormAsync` (asset upload), `MultipartReader` (remoting proxy), `EnableBuffering` (remoting request context) | `AssetUploadHandler.fs`, `Remoting/Proxy.fs`, `Remoting/Stages/RequestContext.fs` |
| Not registered by a default deployment | MVC, SignalR, Blazor, Identity, authentication handlers (Negotiate among them), request decompression, HTTP logging, minimal-API validation, gRPC | the committed `composition-baselines/default-service-descriptors.txt` |
| Not in the pipeline | request localization, IIS integration, HTTP.sys, named-pipe endpoints | no call to `UseRequestLocalization`, `UseIIS`, `UseHttpSys` or `ListenNamedPipe` under `src/` |

## The advisories

"Fixed in" is the first `10.0` version carrying the fix. "Check" is what answers the row today: a pinned version, a
setting, a test (named by its list and case), or none.

| Advisory | Published | What it allows | Affected on 10.0 (fixed in) | Exposed (at `10.0.7`) | Check |
|---|---|---|---|---|---|
| CVE-2025-55315 · GHSA-5rrx-jjjq-q2r5 | 2025-10-14 | Request smuggling through Kestrel's inconsistent parsing | `10.0.0-rc.1` (`10.0.0-rc.2`) | No: every `10.0` GA release carries the fix | pinned version (`global.json` admits no SDK below `10.0.203`, so no release-candidate SDK or runtime) |
| CVE-2026-26130 · GHSA-4vgm-c2wm-63mw | 2026-03-10 | A crafted SignalR message exhausts a buffer | `10.0.0`–`10.0.3` (`10.0.4`) | No: fixed before `10.0.7`; and no SignalR is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-40372 · GHSA-9mv3-2cwr-p262 | 2026-04-21 | Forged authentication cookies and decryption of protected payloads, in the `Microsoft.AspNetCore.DataProtection` NuGet package | package `10.0.0`–`10.0.6` (`10.0.7`) | No: data protection comes from the shared framework; no project references the package | pinned version: no `Directory.Packages.props` row, so a reference fails restore |
| CVE-2026-42899 · GHSA-9v76-4qcc-frgh | 2026-05-12 | An infinite loop an unauthenticated client can trigger; the component is not named | `10.0.0`–`10.0.7` (`10.0.8`) | **Yes**: the component is unstated, so nothing in forge's configuration rules it out | none |
| CVE-2026-45591 · GHSA-f8h2-vmm9-qhj6 | 2026-06-09 | Deeply nested MessagePack arrays overflow the stack in SignalR and Blazor Server | `10.0.0`–`10.0.8` (`10.0.9`) | No: no SignalR or Blazor Server is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-47300 · GHSA-8prm-248r-h957 | 2026-07-14 | Privilege elevation through Negotiate authentication with LDAP roles (improper validation) | package `10.0.0`–`10.0.9` (`10.0.10`) | No: `Microsoft.AspNetCore.Authentication.Negotiate` is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-47303 · GHSA-2p3q-h3hg-jcqq | 2026-07-14 | Privilege elevation through Negotiate authentication (improper parsing) | package `10.0.0`–`10.0.9` (`10.0.10`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-56170 · GHSA-j8gr-8fp3-5q5h | 2026-07-14 | SignalR stateful reconnect denies service to other users | `10.0.0`–`10.0.5` (`10.0.6`) | No: fixed before `10.0.7`; and no SignalR | test: CompositionBaseline, default service descriptors |
| CVE-2026-69304 · GHSA-8cp2-47hg-mfgh | 2026-09-08 | Unbounded request decompression in IIS out-of-process hosting | `10.0.0`–`10.0.11` (`10.0.12`) | No: forge's hosts are Kestrel, the Linux container template, and the serverless hosts; none is IIS | none |
| CVE-2026-70159 · GHSA-334f-vvp4-7g6p | 2026-10-13 | SignalR stateful-reconnect clients block broadcasts indefinitely | `Microsoft.AspNetCore.SignalR.Common` `10.0.0`–`10.0.12` (`10.0.13`) | No: the package is not referenced and no SignalR is registered | pinned version: no `Directory.Packages.props` row |
| CVE-2026-70175 · GHSA-x3vp-85cm-q97r | 2026-10-13 | Identity password-reset and confirmation mail sent to an unvalidated address | runtime and Identity UI `10.0.0`–`10.0.12` (`10.0.13`); SDK templates `10.0.1xx` / `10.0.4xx` | No: no Identity is registered; the pinned SDK band (`10.0.2xx`) is not listed | test: CompositionBaseline, default service descriptors |
| CVE-2026-70179 · GHSA-vrrp-6v32-2p8g | 2026-10-13 | Negotiate LDAP maps a user to an unintended LDAP principal | package `10.0.0`–`10.0.12` (`10.0.13`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-70181 · GHSA-w5qq-qrpp-rf4c | 2026-10-13 | `FileBufferingReadStream` rents buffers eagerly during multipart processing: memory exhaustion | `10.0.0`–`10.0.12` (`10.0.13`) | **Yes**: forge reads multipart bodies (`ReadFormAsync` in the asset upload handler) and buffers remoting request bodies (`EnableBuffering`) | none |
| CVE-2026-70183 · GHSA-494h-xx7x-5frh | 2026-10-13 | A stale Blazor `AuthorizeRouteView` result bypasses `[Authorize]` | `10.0.0`–`10.0.12` (`10.0.13`) | No: forge's client is not Blazor; no components are registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-70186 · GHSA-mf4x-w4gh-4656 | 2026-10-13 | Crafted HTTP/3 reset sequences deadlock Kestrel | `10.0.0`–`10.0.12` (`10.0.13`) | No: HTTP/3 is off (Kestrel's default protocols, which forge does not override) | none |
| CVE-2026-70188 · GHSA-fpq8-4vhr-rcxx | 2026-10-13 | Kestrel accepts newlines in HTTP/2 trailers and HPACK dynamic-table values | `10.0.0`–`10.0.12` (`10.0.13`) | No, on the default listener: plain HTTP does not speak HTTP/2. An operator who configures a TLS endpoint turns HTTP/2 on and is then exposed below `10.0.13` | test: KestrelRequestTarget, "HTTP/2 preface in clear" |
| CVE-2026-70196 · GHSA-57xr-hfxx-jw5x | 2026-10-13 | `FormPipeReader` rescans an incrementally arriving form body: quadratic CPU | `10.0.0`–`10.0.12` (`10.0.13`) | **Yes**: the asset upload handler calls `ReadFormAsync` on any form content type, URL-encoded included | none |
| CVE-2026-88092 · GHSA-rv87-ccxw-8ggf | 2026-10-13 | An aborted HTTP/1 connection reparses unread body bytes as another request: smuggling | `10.0.0`–`10.0.12` (`10.0.13`) | **Yes**: Kestrel's HTTP/1 is forge's listener | none |
| CVE-2026-92707 · GHSA-86xp-94pg-8r6r | 2026-10-13 | SignalR's MessagePack protocol over-allocates on nested arrays | `Microsoft.AspNetCore.SignalR.Protocols.MessagePack` `10.0.0`–`10.0.12` (`10.0.13`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-96230 · GHSA-qjpx-jqm5-h2c4 | 2026-10-13 | Script injection through the Blazor WebAssembly development server's debug page | `Microsoft.AspNetCore.Components.WebAssembly.Server` `10.0.0`–`10.0.12` (`10.0.13`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-96233 | 2026-10-13 | An out-of-bounds read when parsing Hebrew-calendar numbers in dates terminates the process | runtime `10.0.0`–`10.0.12` (`10.0.13`) | No: forge sets no process culture, and its request-path date parsing names the invariant culture; exposure needs a Hebrew-calendar culture | none |
| CVE-2026-96236 · GHSA-f4g7-52wc-p8x7 | 2026-10-13 | Request localization caches attacker-supplied culture names without bound | `10.0.0`–`10.0.12` (`10.0.13`) | No: forge adds no request-localization middleware | none |
| CVE-2026-102870 · GHSA-g27p-qf6j-c96c | 2026-10-13 | Code execution on a developer's machine through the Blazor WebAssembly debug proxy | `Microsoft.AspNetCore.Components.WebAssembly.Server` / `.DevServer` `10.0.0`–`10.0.13` (`10.0.14`) | No: neither package is referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-109468 | 2026-10-15 | Unbounded allocation in `System.Formats.Cbor` | `System.Formats.Cbor` `10.0.0`–`10.0.12` (`10.0.13`) | **Yes**: on `net10.0` the passkey companion's CBOR parser is the shared framework's copy (the `9.0.0` package its dependency names is pruned), and it parses client-supplied attestation and assertion data | none |
| CVE-2026-114146 · GHSA-67wp-ghc2-fw2g | 2026-11-10 | SignalR connections not bound to the negotiated identity: hub calls as the victim | `10.0.0-preview.1`–`10.0.14` (`10.0.15`) | No: no SignalR is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-114147 · GHSA-wr8v-9x5q-ggcm | 2026-11-10 | SignalR Redis scale-out leaves subscriptions behind: resource amplification | `10.0.0-preview.1`–`10.0.14` (`10.0.15`) | No: `Microsoft.AspNetCore.SignalR.StackExchangeRedis` is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-114149 · GHSA-x33c-w48q-qrgc | 2026-11-10 | Multipart processing bypasses the header-count limit | `10.0.0-preview.1`–`10.0.14` (`10.0.15`) | **Yes**: forge parses multipart with `MultipartReader` (remoting proxy) and `ReadFormAsync` (asset upload) | none |
| CVE-2026-114154 · GHSA-3893-7fxc-qvff | 2026-11-10 | Malformed chunked HTTP.sys requests retain resources | `10.0.0`–`10.0.14` (`10.0.15`) | No: forge's server is Kestrel; it never selects HTTP.sys | none |
| CVE-2026-114157 · GHSA-7phj-vgxq-r67h | 2026-11-10 | A Kestrel named-pipe listener loses its namespace ownership to another local user | `10.0.0-preview.1`–`10.0.14` (`10.0.15`) | No: forge never listens on a named pipe | none |
| CVE-2026-109476 · GHSA-xhj5-c3g8-pfj8 | 2026-11-10 | A crafted `X-Forwarded-Prefix` injects cookie path delimiters | `10.0.0-preview.1`–`10.0.14` (`10.0.15`) | No: forge's forwarded-headers options honour `X-Forwarded-For` and `X-Forwarded-Proto` only | test: `ForwardedHeadersTrustTests`, the case asserting the honoured set is exactly `X-Forwarded-For` and `X-Forwarded-Proto` |
| CVE-2026-114148 · GHSA-r6pf-x897-gm86 | 2026-10-25 | Wrong file ownership in Linux runtime tarballs and source-built distributions: local privilege elevation | source-built `10.0.1xx` / `10.0.4xx` | No: forge's container template builds on the vendor's images, not on tarballs or a source build | none |
| CVE-2026-118741 | 2026-11-10 | Identity scaffolding templates mail the request-supplied address | `Microsoft.DotNet.Web.ProjectTemplates.10.0` to `10.0.14`; scaffolding tools to `10.0.2` | No: forge uses neither the web project templates nor the scaffolder | none |
| CVE-2026-133288 · GHSA-j6pp-5g2p-h338 | 2026-12-08 | A race in the IIS module's out-of-process WebSocket handling crashes the host | Hosting Bundle `10.0.0`–`10.0.15` (`10.0.16`) | No: no IIS hosting | none |
| CVE-2026-133290 | 2026-12-08 | On Linux, Negotiate authentication fails to bind LDAP identifiers to the Kerberos principal | runtime `10.0.0`–`10.0.15` (`10.0.16`) | No: no Negotiate authentication is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-133295 · GHSA-r8j6-g85r-97q8 | 2026-12-08 | gRPC JSON transcoding over-allocates on crafted `Any` values | `Microsoft.AspNetCore.Grpc.JsonTranscoding` `10.0.0`–`10.0.15` (`10.0.16`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-133296 · GHSA-c5hg-8685-jpp7 | 2026-12-08 | Slow HTTP/2 and HTTP/3 streams evade the minimum request-body data rate | `10.0.0`–`10.0.15` (`10.0.16`) | No, on the default listener: no HTTP/2 in clear, no HTTP/3. A TLS endpoint turns HTTP/2 on | test: KestrelRequestTarget, "HTTP/2 preface in clear" |
| CVE-2026-133297 · GHSA-33rp-vg57-m8mm | 2026-12-08 | A Blazor Server render-buffer race discloses another circuit's data | `10.0.0`–`10.0.15` (`10.0.16`) | No: no Blazor Server | test: CompositionBaseline, default service descriptors |
| CVE-2026-133299 · GHSA-47mj-p88x-hjwc | 2026-12-08 | SignalR's WebSocket transport holds resources after a non-graceful close | `10.0.0`–`10.0.15` (`10.0.16`) | No: no SignalR is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-136568 · GHSA-rqwp-67g9-2w53 | 2026-12-08 | Quadratic error accumulation in validation | `10.0.0`–`10.0.15` (`10.0.16`) | No: no minimal-API validation is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-136581 · GHSA-47j5-f64q-w7xc | 2026-12-08 | Unbounded Identity passkey attestation and assertion processing | `10.0.0`–`10.0.15` (`10.0.16`) | No: no Identity is registered; forge's passkey companion uses its own WebAuthn library, not Identity | test: CompositionBaseline, default service descriptors |
| CVE-2026-133289 · GHSA-fq9x-gv3c-8fxr | 2026-12-09 | Costly Unicode normalization in Identity | `10.0.0`–`10.0.15` (`10.0.16`) | No: no Identity is registered | test: CompositionBaseline, default service descriptors |
| CVE-2026-133291 · GHSA-cxwx-m655-xx65 | 2026-12-09 | The MVC XML formatter mishandles validation of XML object graphs | `10.0.0`–`10.0.15` (`10.0.16`) | No: no MVC is registered (the server is Giraffe) | test: CompositionBaseline, default service descriptors |
| CVE-2026-133292 · GHSA-ffhp-5cmr-mj35 | 2026-12-09 | Newtonsoft.Json MVC input keeps deserializing past the model-state error limit | `Microsoft.AspNetCore.Mvc.NewtonsoftJson` `10.0.0`–`10.0.15` (`10.0.16`) | No: the package is not referenced | pinned version: no `Directory.Packages.props` row |
| CVE-2026-133298 · GHSA-c35g-x539-955v | 2026-12-09 | MVC model binding of case-variant collection indexes consumes excessive resources | `10.0.0`–`10.0.15` (`10.0.16`) | No: no MVC is registered | test: CompositionBaseline, default service descriptors |

Rows: 44. Exposed at `10.0.7`: 6. Exposed at `10.0.16`: 0.

A "test: CompositionBaseline" check is the case "a default deployment's service descriptors match the committed
baseline": registering the named feature in a default deployment changes the descriptor list and fails it. A
"pinned version: no `Directory.Packages.props` row" check holds because packages are managed centrally, so a
`PackageReference` to a package with no row fails restore.

## What is unanswered

Every row whose check is "none", with what would answer it.

| Advisory | Exposed at `10.0.7` | What would answer it |
|---|---|---|
| CVE-2026-42899 | yes | A runtime floor: a test or preflight that fails below `Microsoft.AspNetCore.App` `10.0.8` |
| CVE-2026-70181 | yes | A runtime floor at `10.0.13` |
| CVE-2026-70196 | yes | A runtime floor at `10.0.13` |
| CVE-2026-88092 | yes | A runtime floor at `10.0.13` |
| CVE-2026-109468 | yes | A runtime floor at `10.0.13` for every deployment that composes the passkey companion |
| CVE-2026-114149 | yes | A runtime floor at `10.0.15` |
| CVE-2026-69304 | no | A test that the composed host never adds IIS integration |
| CVE-2026-70186 | no | A test that the listener's protocols exclude HTTP/3 |
| CVE-2026-96233 | no | A test that no request-path date parse uses the process culture |
| CVE-2026-96236 | no | A census of the middleware pipeline that fails on request localization |
| CVE-2026-114148 | no | A test over the container templates' base images |
| CVE-2026-114154 | no | A test that the composed host's server is Kestrel |
| CVE-2026-114157 | no | A test that no endpoint is a named pipe |
| CVE-2026-118741 | no | Nothing in this repository: it ships no project-template or scaffolder output |
| CVE-2026-133288 | no | The same test as CVE-2026-69304 |

One runtime floor at `10.0.16`, the newest fix in the table, answers all six exposed rows at once. Raising
`global.json` to an SDK whose bundled runtime is at least `10.0.16` raises the floor the pins admit, but a
deployment can still run an older runtime; only an assertion at start-up or in the gate closes that.

## Out of scope, and why

| Advisory | Why it is not a row |
|---|---|
| CVE-2026-133302, CVE-2026-136572, CVE-2026-136580, CVE-2026-118748, CVE-2026-118749, CVE-2026-114150, CVE-2026-114156, CVE-2026-109481 | Affect `11.0` only. CVE-2026-114156 (`PathString.StartsWithSegments` and an encoded backslash) is the reason the pin carries an "encoded backslash" case |
| CVE-2026-109478 | Affects `8.0` and early `9.0` previews only |
| CVE-2026-118750 | Affects `Microsoft.AspNetCore.WebUtilities` `2.3.x` only; the `8.0.23` row in `Directory.Packages.props` is not on that line, and no project references it |
| The 20 advisories in the repository's list dated before 2025-10 | Affect `8.0` and earlier only |
| CVE-2026-45646, CVE-2026-50506, CVE-2026-57099 | OData for ASP.NET Core, on its own `9.x` version line; not referenced by forge |
| CVE-2026-48509 | MessagePack for C#, a third-party library; forge pins MessagePack `3.1.12`, after the `3.1.7` fix |
| CVE-2026-111497 and the other `.NET` runtime advisories | Runtime advisories, not ASP.NET Core ones. The Brotli decoder advisory names ASP.NET Core request decompression, which forge does not add |

Which forwarded headers are believed, and from which peers, is an open phase's and is not repeated here.

## What Kestrel hands a handler

`src/ToolUp.Platform.Tests/InProcess/KestrelRequestTargetTests.fs` (list `KestrelRequestTarget`) starts a real
Kestrel listener on `127.0.0.1` and an ephemeral port, built as forge's default loopback listen plan builds it, and
writes each request line below over a raw socket. Each case records the status Kestrel answered before any handler
ran, or the `HttpRequest.Path`, `HttpRequest.PathBase` and `IHttpRequestFeature.RawTarget` the handler saw. Control
characters and non-ASCII are written `<XX>`. The expected values are literals in the test, so a runtime that changes
one fails that case by name. Read on runtime `10.0.16`.

| Case | Request target sent | Kestrel's answer, or `Path` · `PathBase` · raw target |
|---|---|---|
| encoded slash | `/a%2Fb` | `/a%2Fb` · empty · `/a%2Fb` |
| dot segment | `/a/../b` | `/b` · empty · `/a/../b` |
| encoded dot segment | `/a/%2E%2E/b` | `/b` · empty · `/a/%2E%2E/b` |
| backslash | `/a\b` | `/a\b` · empty · `/a\b` |
| encoded backslash | `/a%5Cb` | `/a\b` · empty · `/a%5Cb` |
| NUL | `/a`, a NUL byte, `b` | 400 |
| encoded NUL | `/a%00b` | 400 |
| overlong UTF-8 | `/a%C0%AFb` | `/a%C0%AFb` · empty · `/a%C0%AFb` |
| raw overlong UTF-8 | `/a`, bytes `C0 AF`, `b` | 400 |
| doubled slash | `/a//b` | `/a//b` · empty · `/a//b` |
| trailing dot | `/a/b.` | `/a/b.` · empty · `/a/b.` |
| trailing dot segment | `/a/.` | `/a/` · empty · `/a/.` |
| absolute-form | `http://127.0.0.1/a/b` | `/a/b` · empty · `http://127.0.0.1/a/b` |
| absolute-form naming another host | `http://other.example/a/b` (Host `127.0.0.1`) | 400 |
| HTTP/2 preface in clear | `PRI * HTTP/2.0` and the rest of the preface | an HTTP/2 GOAWAY, error `HTTP_1_1_REQUIRED` (`0x0d`) |

Six cases are beyond the nine the pin was asked for, each because an advisory or a row above calls for it: the
encoded backslash (CVE-2026-114156 is about a percent-encoded backslash and segment matching), the encoded NUL and the
raw overlong bytes (the raw-byte twins of two asked-for cases, to show which form Kestrel refuses), the trailing dot
segment (the other reading of "trailing dot"), the absolute-form naming another host (which host a handler sees), and
the HTTP/2 preface (CVE-2026-70188 and CVE-2026-133296 need HTTP/2 to be reachable).

**What the pin says.** `PathBase` is empty in every case: nothing in Kestrel sets it. Of the targets Kestrel
admits, four reach the handler with the path no longer showing what the client sent, so a rule that must see them
reads the raw target: the dot segment, the encoded dot segment and the trailing dot segment (the path shows the
segments already removed, `/b` and `/a/`), and the encoded backslash (the path shows a backslash, the same as a
literal one; only the raw target shows `%5C`). The absolute-form target's scheme and authority are also in the raw
target only. The encoded slash and the overlong encoding stay percent-encoded in the path, so they are visible there,
but a rule reading the path must not treat `%2F` as a separator; the backslash, the doubled slash and the trailing dot
are visible in the path as sent. A NUL in either form, raw non-ASCII bytes, an absolute-form target naming another
host and the HTTP/2 preface never reach a handler. The pin covers the request line only: it says nothing of the
headers or the body.

**Strictness below the request head.** Eight rows concern bytes below the request head: request framing
(CVE-2025-55315, CVE-2026-88092, CVE-2026-114154), HTTP/2 trailers and body rate (CVE-2026-70188, CVE-2026-133296) and
form and multipart bodies (CVE-2026-70181, CVE-2026-70196, CVE-2026-114149). Each is a defect inside the vendor's
parser, below anything a handler is shown, and each is answered by the runtime version that fixes it; no rule over
the request a handler sees would have caught one. The four of them forge is exposed to at `10.0.7` are all answered by
a runtime floor, which no rule over bytes replaces.
