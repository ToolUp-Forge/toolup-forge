// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.GitHubApi

open System
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading.Tasks
open ToolUp.Platform.ProviderExceptions
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

// ─── Narrow GitHub REST facade ───────────────────────────────────────
//
// Every GitHub HTTP call the companion makes lives here — the single
// seam a GitHub-API change would touch (mirrors the companion-authoring
// guide's "narrow facade / one Native.fs" rule for the wire surface).
// Everything above it is provider logic in ordinary managed F#.
//
// Calls are built as per-request `HttpRequestMessage`s (headers set on
// the request, not the client) so a process-wide shared `HttpClient` is
// safe: GitHub *requires* a `User-Agent` on every request and we must
// never bake one caller's bearer onto a shared client's default headers.
//
// No `Octokit` / vendor SDK dependency (GP 1) — GitHub's REST surface is
// permissive enough for BCL `HttpClient` + `System.Text.Json`, keeping
// the companion's dep graph and OSS supply-chain surface minimal.

/// The identity GitHub reports for a validated token. `Id` is the
/// numeric, immutable, never-reused account id — the right stable
/// `UserId`; `Login` (the @handle) can be renamed and must not key
/// identity.
type GitHubUser = {
    Id: int64
    Login: string
    Name: string option
    Email: string option
}

/// Typed failure modes of a GitHub API call. Kept distinct so the
/// provider maps each to the right log level + metric without parsing
/// message strings.
type GitHubApiError =
    /// 401 — GitHub rejected the bearer (revoked / never valid / wrong
    /// token type). The authoritative "this is not a real identity".
    | Unauthorized
    /// 403 — reachable + authenticated but refused: a missing token
    /// scope, SSO-enforcement block, or (with `x-ratelimit-remaining: 0`)
    /// a spent rate-limit budget. Carries GitHub's own message.
    | Forbidden of message: string
    /// Network / transport failure reaching the API — infrastructure
    /// trouble, not a credential problem.
    | NetworkError of message: string
    /// A 2xx body that could not be parsed into the expected shape, or
    /// an unexpected non-2xx status. Carries a short, secret-free note.
    | MalformedResponse of message: string

/// GitHub REST API version pin (the `X-GitHub-Api-Version` header).
/// GitHub honours dated versions; pinning shields the companion from a
/// breaking default-version bump.
[<Literal>]
let private apiVersion = "2022-11-28"

let private trimBase (apiBaseUrl: string) = apiBaseUrl.TrimEnd('/')

/// Build a request carrying an `Authorization` value + the headers
/// GitHub's API contract requires.
let private mkRequestWith
    (method: HttpMethod)
    (authorization: string)
    (userAgent: string)
    (url: string)
    : HttpRequestMessage =
    let req = new HttpRequestMessage(method, url)

    req.Headers.TryAddWithoutValidation("Authorization", authorization) |> ignore

    req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json")
    |> ignore

    req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", apiVersion)
    |> ignore

    req.Headers.TryAddWithoutValidation("User-Agent", userAgent) |> ignore
    req

/// Build a GET request carrying the bearer. `token` rides
/// `Authorization: Bearer` — GitHub accepts both `Bearer <t>` and
/// `token <t>`; Bearer is the modern form.
let private mkRequest (userAgent: string) (token: string) (url: string) : HttpRequestMessage =
    mkRequestWith HttpMethod.Get ("Bearer " + token) userAgent url

let private tryGetString (name: string) (el: JsonElement) : string option =
    match el.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
    | _ -> None

/// Classify a non-success response into the typed error. 401 → the
/// authoritative rejection; 403/429 → forbidden/rate-limited; anything
/// else → unexpected. The body is read for GitHub's `message` field but
/// never echoed wholesale (it can restate request detail).
let private classifyFailure (status: HttpStatusCode) (body: string) : GitHubApiError =
    let message =
        try
            use doc = JsonDocument.Parse body
            tryGetString "message" doc.RootElement |> Option.defaultValue ""
        with _ ->
            ""

    match int status with
    | 401 -> Unauthorized
    | 403
    | 429 -> Forbidden(if message = "" then string status else message)
    | other -> MalformedResponse(sprintf "unexpected HTTP %d from GitHub API" other)

/// `POST {base}/applications/{client_id}/token` — GitHub's check-token
/// endpoint. Authenticated with the OAuth app's own client id + secret
/// (HTTP Basic), it answers 200 only for a live token GitHub issued to
/// THAT app; a token issued to any other app, a personal access token,
/// or a revoked token is a 404. So `Ok ()` here binds the bearer to this
/// deployment's app, which `GET /user` alone cannot: `/user` answers for
/// any token GitHub minted, whoever it was minted for.
///
/// 404 / 422 → `Unauthorized` (the token is not this app's). 401 → the
/// app's own client credentials were refused, a deployment fault
/// reported as `Forbidden` with a message that says so. A 200 whose
/// `app.client_id` is not `clientId` is refused as `Unauthorized`.
let checkToken
    (httpClient: HttpClient)
    (userAgent: string)
    (apiBaseUrl: string)
    (clientId: string)
    (clientSecret: string)
    (token: string)
    : Async<Result<unit, GitHubApiError>> =
    async {
        try
            let url =
                trimBase apiBaseUrl
                + "/applications/"
                + Uri.EscapeDataString clientId
                + "/token"

            let basic =
                Convert.ToBase64String(Text.Encoding.UTF8.GetBytes(clientId + ":" + clientSecret))

            use req = mkRequestWith HttpMethod.Post ("Basic " + basic) userAgent url

            req.Content <-
                new StringContent(
                    JsonSerializer.Serialize {| access_token = token |},
                    Text.Encoding.UTF8,
                    "application/json"
                )

            let! resp = httpClient.SendAsync req |> Async.AwaitTask
            let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask

            match int resp.StatusCode with
            | 200 ->
                try
                    use doc = JsonDocument.Parse body

                    let issuedTo =
                        match doc.RootElement.TryGetProperty "app" with
                        | true, app when app.ValueKind = JsonValueKind.Object -> tryGetString "client_id" app
                        | _ -> None

                    match issuedTo with
                    | Some issued when String.Equals(issued, clientId, StringComparison.Ordinal) -> return Ok()
                    | Some _ -> return Error Unauthorized
                    | None -> return Error(MalformedResponse "GitHub check-token response missing 'app.client_id'")
                with :? JsonException ->
                    return Error(MalformedResponse "GitHub check-token response was not valid JSON")
            | 404
            | 422 -> return Error Unauthorized
            | 401 -> return Error(Forbidden "GitHub refused this deployment's OAuth app client id and secret")
            | _ -> return Error(classifyFailure resp.StatusCode body)
        with
        | ProviderException(ex: HttpRequestException) -> return Error(NetworkError ex.Message)
        | :? TaskCanceledException -> return Error(NetworkError "request to GitHub API timed out")
    }

/// `GET {base}/user` — resolve the identity behind a bearer. The 200
/// body is `{ id, login, name, email, … }`; `name` / `email` are
/// nullable (email is null unless the user made it public). A 200 here
/// proves GitHub minted the token, not that it was minted for this
/// deployment's app: `checkToken` is the binding, and runs first.
let getUser
    (httpClient: HttpClient)
    (userAgent: string)
    (apiBaseUrl: string)
    (token: string)
    : Async<Result<GitHubUser, GitHubApiError>> =
    async {
        try
            use req = mkRequest userAgent token (trimBase apiBaseUrl + "/user")
            let! resp = httpClient.SendAsync req |> Async.AwaitTask
            let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask

            if not resp.IsSuccessStatusCode then
                return Error(classifyFailure resp.StatusCode body)
            else
                try
                    use doc = JsonDocument.Parse body
                    let root = doc.RootElement

                    match root.TryGetProperty "id" with
                    | true, idEl when idEl.ValueKind = JsonValueKind.Number ->
                        return
                            Ok {
                                Id = idEl.GetInt64()
                                Login = tryGetString "login" root |> Option.defaultValue ""
                                Name = tryGetString "name" root
                                Email = tryGetString "email" root
                            }
                    | _ -> return Error(MalformedResponse "GitHub /user response missing numeric 'id'")
                with :? JsonException ->
                    return Error(MalformedResponse "GitHub /user response was not valid JSON")
        with
        | ProviderException(ex: HttpRequestException) -> return Error(NetworkError ex.Message)
        | :? TaskCanceledException -> return Error(NetworkError "request to GitHub API timed out")
    }

/// `GET {base}/user/emails` — best-effort primary-verified email lookup
/// when `/user` returned none. Requires the token's `user:email` scope;
/// a 403 (scope absent) is folded to `Ok None` so the caller degrades
/// silently rather than failing the whole validation over an optional
/// field.
let getPrimaryEmail
    (httpClient: HttpClient)
    (userAgent: string)
    (apiBaseUrl: string)
    (token: string)
    : Async<Result<string option, GitHubApiError>> =
    async {
        try
            use req = mkRequest userAgent token (trimBase apiBaseUrl + "/user/emails")
            let! resp = httpClient.SendAsync req |> Async.AwaitTask
            let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask

            if resp.StatusCode = HttpStatusCode.Forbidden then
                // Token lacks the `user:email` scope — expected when the
                // deployment didn't request it. Optional enrichment, so
                // this is a `None`, not a failure.
                return Ok None
            elif not resp.IsSuccessStatusCode then
                return Error(classifyFailure resp.StatusCode body)
            else
                try
                    use doc = JsonDocument.Parse body

                    let primary =
                        doc.RootElement.EnumerateArray()
                        |> Seq.tryFind (fun el ->
                            (match el.TryGetProperty "primary" with
                             | true, p -> p.ValueKind = JsonValueKind.True
                             | _ -> false)
                            && (match el.TryGetProperty "verified" with
                                | true, v -> v.ValueKind = JsonValueKind.True
                                | _ -> false))
                        |> Option.bind (tryGetString "email")

                    return Ok primary
                with :? JsonException ->
                    return Error(MalformedResponse "GitHub /user/emails response was not valid JSON")
        with
        | ProviderException(ex: HttpRequestException) -> return Error(NetworkError ex.Message)
        | :? TaskCanceledException -> return Error(NetworkError "request to GitHub API timed out")
    }

/// `GET {base}/user/memberships/orgs/{org}` — is the *authenticated*
/// user an active member of `org`? 200 with `state = "active"` ⇒ member;
/// 200 `state = "pending"` (invited, not accepted) ⇒ not yet a member;
/// 403 / 404 ⇒ not a member (or the token lacks `read:org`). Requires
/// the `read:org` scope to see private memberships.
let checkOrgMembership
    (httpClient: HttpClient)
    (userAgent: string)
    (apiBaseUrl: string)
    (token: string)
    (org: string)
    : Async<Result<bool, GitHubApiError>> =
    async {
        try
            let url = trimBase apiBaseUrl + "/user/memberships/orgs/" + Uri.EscapeDataString org
            use req = mkRequest userAgent token url
            let! resp = httpClient.SendAsync req |> Async.AwaitTask
            let! body = resp.Content.ReadAsStringAsync() |> Async.AwaitTask

            match resp.StatusCode with
            | HttpStatusCode.OK ->
                try
                    use doc = JsonDocument.Parse body
                    let state = tryGetString "state" doc.RootElement
                    return Ok(state = Some "active")
                with :? JsonException ->
                    return Error(MalformedResponse "GitHub membership response was not valid JSON")
            | HttpStatusCode.Forbidden
            | HttpStatusCode.NotFound ->
                // Not a member, or the token cannot see the membership.
                // Either way the user is not an admitted active member.
                return Ok false
            | HttpStatusCode.Unauthorized -> return Error Unauthorized
            | other -> return Error(MalformedResponse(sprintf "unexpected HTTP %d checking org membership" (int other)))
        with
        | ProviderException(ex: HttpRequestException) -> return Error(NetworkError ex.Message)
        | :? TaskCanceledException -> return Error(NetworkError "request to GitHub API timed out")
    }