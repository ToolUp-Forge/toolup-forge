// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.AuthProviderHarness

open System
open System.Net
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Metrics
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// Requests and tokens for the auth-provider cases, core and companion.

let mkContext () = DefaultHttpContext() :> HttpContext

let withHeader (name: string) (value: string) (ctx: HttpContext) =
    ctx.Request.Headers[name] <- StringValues value
    ctx

// Wrap an `HttpContext` for the IAuthProvider boundary. `bearerCtx` applies this at construction time so most
// callsites pass `bearerCtx token` directly to `provider.GetUser` /
// `provider.ValidateRequest`. Callers building a custom context via
// `mkContext () |> withHeader …` pipe through `toReq` at the end.
let toReq (ctx: HttpContext) =
    ToolUp.Platform.Scope.RequestContextBuilder.ofHttpContext ctx

// ─── HS256 JWT minter (tests only) ──────────────────────────────────

module JwtMinter =
    let private base64UrlEncode (bytes: byte[]) =
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=')

    /// Mint an HS256 JWT for a given set of claims. Claims is a list of
    /// (name, value) — all values are serialised as strings EXCEPT `exp`
    /// / `iat` / `nbf` which are emitted as numbers. Keep the test
    /// fixture format narrow; the provider parses the payload with
    /// System.Text.Json and reads the specific claims it cares about.
    /// Mint an HS256 JWT whose payload is `payloadJson` verbatim, so a test
    /// can sign a payload no claim list produces.
    let mintRaw (secret: string) (payloadJson: string) =
        let header = """{"alg":"HS256","typ":"JWT"}"""
        let headerB64 = base64UrlEncode (Encoding.UTF8.GetBytes header)
        let payloadB64 = base64UrlEncode (Encoding.UTF8.GetBytes payloadJson)

        let message = Encoding.UTF8.GetBytes $"{headerB64}.{payloadB64}"
        use hmac = new HMACSHA256(Encoding.UTF8.GetBytes secret)
        let signature = hmac.ComputeHash message
        let sigB64 = base64UrlEncode signature

        $"{headerB64}.{payloadB64}.{sigB64}"

    let mint (secret: string) (claims: (string * obj) list) =
        let dict = System.Collections.Generic.Dictionary<string, obj>()

        for k, v in claims do
            dict[k] <- v

        mintRaw secret (JsonSerializer.Serialize(dict, JsonSerializerOptions()))

let futureExp () =
    DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds() |> box

let pastExp () =
    DateTimeOffset.UtcNow.AddHours(-1.0).ToUnixTimeSeconds() |> box

let bearerCtx (token: string) =
    mkContext () |> withHeader "Authorization" ("Bearer " + token) |> toReq

// ─── Claim-mapping seam (AuthConfig.ClaimMapping) ────────────────────
//
// `AuthConfig.ClaimMapping` names the claims projected onto
// `AuthenticatedUser.UserId` / `TenantId` in place of the built-in
// `sub`. It is the substrate generalisation of the per-IdP claim-
// remapping decorator the `EntraExternalId` companion carried until its
// Phase 749 removal, and it is deliberately STRICTER than that
// decorator was: the companion's chain treated a refused or absent
// claim as "fall through to the next candidate", whereas the seam
// rejects.
//
// This pack asserts three things, and the third is the one that would
// otherwise rot:
//
//   1. **GP 11** — `ClaimMapping = None` leaves the resolved identity
//      byte-identical, and the payload is not even re-read.
//   2. **Fail-closed semantics** across every way a named claim can be
//      unusable: absent, non-string (three JSON kinds), empty, and
//      refused by `IdentitySanitiser`. Each is asserted to reject AND
//      to name the claim, because a rejection with an unattributable
//      message is what turns a five-minute config fix into an outage.
//   3. **The companion's recorded behaviour**, ported at Phase 749.
//      Until that phase these cases drove BOTH shipped entry points
//      over the same fixture tokens, with the companion as the live
//      oracle; the pre-removal run was green on every vector below
//      (25/25), which is the parity proof the removal was gated on.
//      The companion is gone, so what survives is its RECORDED answer
//      per vector, kept as a literal beside the seam's. Parity is
//      asserted where the two agreed (a token carrying the claim) and
//      the DIVERGENCE is pinned where they deliberately differed (a
//      token that does not) — the divergence is the one migration
//      hazard a consumer coming off the companion can be bitten by, so
//      it stays asserted rather than becoming prose.

module ClaimMappingFixture =
    /// A token in the shape the mapping re-reads: real base64url
    /// segments, junk signature. `applyValidatedClaimMapping` verifies
    /// nothing — that already happened upstream — so signing it would
    /// test nothing and would obscure that this is a post-validation
    /// re-read. These are the removed companion's own fixture vectors,
    /// kept at Phase 749 rather than rewritten.
    let token (claims: (string * string) list) =
        let escape (s: string) =
            s
            |> String.collect (fun ch ->
                match ch with
                | '"' -> "\\\""
                | '\\' -> "\\\\"
                | c when Char.IsControl c -> sprintf "\\u%04x" (int c)
                | c -> string c)

        let body =
            claims
            |> List.map (fun (k, v) -> sprintf "\"%s\":\"%s\"" k (escape v))
            |> String.concat ","

        let b64 (bytes: byte[]) =
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

        let header = b64 (Encoding.UTF8.GetBytes """{"alg":"RS256","typ":"JWT"}""")
        let payload = b64 (Encoding.UTF8.GetBytes $"{{{body}}}")
        $"{header}.{payload}.not-a-signature"

    /// A token whose payload carries a claim of a NON-string JSON kind.
    /// Built separately because the string-escaping shape above cannot
    /// express it, and "present but not a string" is a distinct
    /// rejection reason the provider reports differently.
    let tokenRawJson (payloadJson: string) =
        let b64 (bytes: byte[]) =
            Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')

        let header = b64 (Encoding.UTF8.GetBytes """{"alg":"RS256","typ":"JWT"}""")
        $"{header}.{b64 (Encoding.UTF8.GetBytes payloadJson)}.not-a-signature"

    /// The inner provider's already-sanitised output — the value the
    /// removed companion fell back to and the seam does not.
    let innerUser: AuthenticatedUser = {
        UserId = UserId "inner-sanitised-subject"
        DisplayName = "Inner Display Name"
        Email = Some "inner@example.com"
        TenantId = Some "inner-tenant"
        Roles = []
        DirectoryRoles = []
        Admission = ToolUp.Platform.Auth.PrincipalAdmission.Member
    }

    /// The Entra mapping, expressed as a `ClaimMapping`. This IS the
    /// migration: `oid` -> UserId, `tid` -> TenantId, on the generic
    /// provider, with no companion in the graph.
    let entraShaped: ClaimMapping = {
        UserIdClaim = Some "oid"
        TenantIdClaim = Some "tid"
        RolesClaim = None
        GroupsClaim = None
        GroupAliases = Map.empty
        AllowedTenants = []
        RequiredRoles = []
        ApiRoleGrants = Set.empty
        AdmitTeamMembers = false
        PublicationReaders = []
    }

/// What a refused credential leaves in the audit trail, read through the
/// page gate's own writer (`SurfaceEnforcement.recordRefusedCredential`) with
/// a hook that keeps each denial it is handed. Shared by the bearer
/// providers' tests.
module RefusalAudit =
    type private RecordingHook() =
        let rows = Collections.Concurrent.ConcurrentQueue<AuthDenial>()
        member _.Rows = List.ofSeq rows

        interface IAuthAuditHook with
            member _.RecordDenial denial =
                rows.Enqueue denial
                async.Return()

    /// Present the request `prepare` shapes to `provider` on the lenient path
    /// and then on the strict one, and return the denials the page gate
    /// writes after each.
    let rowsFor (provider: IAuthProvider) (prepare: HttpContext -> unit) : Async<AuthDenial list> = async {
        let hook = RecordingHook()

        let services =
            ServiceCollection().AddSingleton<IAuthAuditHook>(hook).BuildServiceProvider()

        let fresh () =
            let ctx = DefaultHttpContext(RequestServices = services) :> HttpContext
            prepare ctx
            ctx

        let lenient = fresh ()
        let! _ = provider.GetUser(toReq lenient)
        SurfaceEnforcement.recordRefusedCredential lenient
        let strict = fresh ()
        let! _ = provider.ValidateRequest(toReq strict)
        SurfaceEnforcement.recordRefusedCredential strict
        return hook.Rows
    }

    /// Both paths wrote one row whose verdict is `expected`, or, with `None`,
    /// neither wrote any; and no row carries any of `secrets`.
    let expectRows (expected: string option) (secrets: string list) (rows: AuthDenial list) : unit =
        match expected with
        | None -> Expect.isEmpty rows "a request with no credential writes no row"
        | Some reasonClass ->
            Expect.equal (rows |> List.map _.Verdict) [ reasonClass; reasonClass ] $"one {reasonClass} row per path"

        let written = rows |> List.map (sprintf "%A") |> String.concat "\n"

        for secret in secrets do
            Expect.isFalse (written.Contains secret) "no credential or claim content reaches the row"