module ToolUp.AuthProviders.EntraDirectory

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Text.Json
open Azure.Core
open Azure.Identity
open ToolUp.Platform

// ─── Microsoft Graph IUserDirectory companion ───────────────────────
//
// Implements `IUserDirectory` against Microsoft Graph:
//
//   * `SearchUsers` → `GET /users?$filter=startswith(displayName,'q') …`
//     Requires `User.ReadBasic.All` (or `"User.Read.All"`) application
//     permission. Powers the SDK's invitation-form typeahead.
//
//   * `ResolveUsers` → `POST /directoryObjects/getByIds`
//     Reverse batch lookup (id → display name + email) for the
//     Platform-Management admin tables. Same `User.ReadBasic.All`
//     permission as SearchUsers; up to 1000 ids per request.
//
//   * `IAudienceDirectory.GroupMembers` (`EntraDirectoryAudience`) →
//     `GET /groups/{id}/transitiveMembers/microsoft.graph.user`, paged
//     through `@odata.nextLink`. Requires `"GroupMember.Read.All"` beside
//     `User.ReadBasic.All`. Reads who is in a group, nested groups
//     included, at the moment a report is sent.
//
//   * `NotifyInvitation` → `POST /users/{senderOid}/sendMail`
//     Requires `Mail.Send` application permission, scoped to the
//     mailbox identified by `SenderUserId`. Sends a branded
//     "you've been invited to <team>" email to the invitee.
//     When `SenderUserId = None`, the call returns `Error` and the
//     team-invite handler silently skips notification — the invite
//     still lands via the existing pending-by-email store.
//
// **Authentication model.** App-only via Azure Identity's
// `DefaultAzureCredential`:
//
//   - On Azure (App Service, Container Apps, AKS, etc.) the system /
//     user-assigned managed identity is picked up automatically.
//   - Locally, `DefaultAzureCredential` walks env vars → VS sign-in →
//     Azure CLI (`az login`) → Azure PowerShell. For local dev, run
//     `az login` once; the SDK caches the access token.
//
// Both permissions are application-scoped — the calling identity
// (typically a managed identity) gets the role assignment in Entra
// once; tenant admin consent is required. See README for the
// PowerShell snippet.
//
// **Query shape.** Graph's `$filter=startswith(...)` against
// `displayName`, `mail`, and `userPrincipalName` is the most
// operator-friendly: matches against any of the three surface.
// The `ConsistencyLevel: eventual` header future-proofs the request
// for `$count` / `$search` semantics we may want later.
//
// **Caching.** A single `HttpClient` + a single `TokenCredential` are
// shared across calls. Azure Identity caches tokens in-process; the
// companion does not add its own cache layer.
//
// **Errors.** Transient Graph 429 / 5xx surface as
// `Error "directory unavailable: …"`. Mail-send failures surface as
// `Error "notification unavailable: …"` — `TeamInvitationHandler`
// swallows the error and the pending-invite store entry remains
// authoritative.

/// Configuration for `EntraDirectoryUserDirectory`. Two fields:
///
/// - `GraphEndpoint` — Graph base URL. Defaults to commercial cloud;
///   national clouds (US Gov, China) override.
/// - `SenderUserId` — Entra `oid` of the mailbox outbound invitation
///   emails are sent FROM. `None` disables `NotifyInvitation` (the
///   companion still does directory search). Wire a dedicated service
///   account such as `invites@yourdomain.example` so the From: header
///   matches the brand voice of the email.
type EntraDirectoryConfig = {
    /// Graph endpoint base — e.g. `https://graph.microsoft.com` (default,
    /// commercial cloud), `https://graph.microsoft.us` (US Gov),
    /// `https://microsoftgraph.chinacloudapi.cn` (China). Trailing slash
    /// optional; the companion normalises.
    GraphEndpoint: string
    /// Entra `oid` of the mailbox that outbound `NotifyInvitation`
    /// emails are sent FROM. Set to the object id of a service-account
    /// mailbox the managed identity has `Mail.Send` over. `None`
    /// disables `NotifyInvitation` (the substrate's other capability —
    /// `SearchUsers` — is unaffected).
    SenderUserId: string option
}

module EntraDirectoryConfig =
    let defaults = {
        GraphEndpoint = "https://graph.microsoft.com"
        SenderUserId = None
    }

// ─── Internal: shared HttpClient + token credential ──────────────────

module private GraphState =
    // One HttpClient process-wide; `HttpClientFactory` is the canonical
    // ASP.NET Core idiom but the companion is constructed before DI is
    // wired (it lives in compose-time `withUserDirectory`). The static
    // `HttpClient` is safe because the companion is itself a singleton
    // resolved from DI; one client survives the process lifetime.
    let private httpClient = new HttpClient(Timeout = TimeSpan.FromSeconds 15.0)

    let getClient () : HttpClient = httpClient

    // `DefaultAzureCredential` is also process-wide. Azure Identity
    // caches tokens internally so consecutive `GetTokenAsync` calls
    // within the token lifetime return the cached value without
    // touching IMDS / the STS.
    let private credential = DefaultAzureCredential() :> TokenCredential

    let getCredential () : TokenCredential = credential

    /// A Graph token for `endpoint` (a normalised base URL), from the
    /// process-wide credential.
    let acquireToken (endpoint: string) : Async<string> = async {
        let! ct = Async.CancellationToken
        let request = TokenRequestContext [| sprintf "%s/.default" endpoint |]
        let! token = credential.GetTokenAsync(request, ct).AsTask() |> Async.AwaitTask
        return token.Token
    }

// ─── Internal: Graph response shape ──────────────────────────────────

// STJ requires a PUBLIC parameterless constructor.
// `type private` on the record makes `[<CLIMutable>]`'s generated
// ctor non-public, and `JsonSerializer.Deserialize` rejects it with
// `Deserialization of types without a parameterless constructor ...
// is not supported. Type 'GraphUsersResponse'`. Dropping `private`
// keeps the type module-internal (still not exported from the .fs
// file's namespace surface) but gives STJ a public ctor to reach.
[<CLIMutable>]
type GraphUser = {
    id: string
    displayName: string
    mail: string
    userPrincipalName: string
}

[<CLIMutable>]
type GraphUsersResponse = { value: GraphUser array }

// ─── Internal: invitation-email rendering ────────────────────────────

let private roleLabel (role: TeamRole) =
    match role with
    | Owner -> "Owner"
    | Admin -> "Admin"
    | Member -> "Member"

let private renderInvitationHtml (n: InvitationNotification) : string =
    let enc (s: string) = WebUtility.HtmlEncode s

    let inviterLine =
        match n.InviterName with
        | Some name -> sprintf "<p>%s has invited you" (enc name)
        | None -> "<p>You've been invited"

    sprintf
        """<html><body style="font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; color: #222;">
%s to join the <strong>%s</strong> team on <strong>%s</strong> as a <strong>%s</strong>.</p>
<p><a href="%s" style="display: inline-block; padding: 10px 18px; background: #6b21a8; color: white; text-decoration: none; border-radius: 6px;">Open %s</a></p>
<p style="color: #666; font-size: 12px;">Sign in with your work account to accept this invitation. If the button doesn't work, paste this URL into your browser: %s</p>
</body></html>"""
        inviterLine
        (enc n.TeamName)
        (enc n.AppName)
        (roleLabel n.Role)
        n.RedirectUrl
        (enc n.AppName)
        n.RedirectUrl

let private buildSendMailPayload (n: InvitationNotification) : string =
    // Build the Graph `sendMail` request body by hand. Hand-rolling
    // (rather than reaching for a JSON object DOM) keeps the
    // dependency surface to just `System.Text.Json`. The HTML body
    // and free-form fields are escaped via `JsonEncodedText` /
    // `JsonSerializer.Serialize` so quotes / backslashes round-trip
    // cleanly through Graph.
    let encStr (s: string) = JsonSerializer.Serialize s
    let html = renderInvitationHtml n
    let subject = sprintf "You've been invited to %s on %s" n.TeamName n.AppName

    sprintf
        """{"message":{"subject":%s,"body":{"contentType":"HTML","content":%s},"toRecipients":[{"emailAddress":{"address":%s}}]},"saveToSentItems":false}"""
        (encStr subject)
        (encStr html)
        (encStr n.Email)

// ─── IUserDirectory implementation ───────────────────────────────────

/// Graph-backed `IUserDirectory`. One instance per deployment;
/// registered via `ServerApp.withUserDirectory`.
type EntraDirectoryUserDirectory(config: EntraDirectoryConfig) =
    let normalisedEndpoint = config.GraphEndpoint.TrimEnd('/')

    let jsonOptions =
        let o = JsonSerializerOptions()
        o.PropertyNameCaseInsensitive <- true
        o

    // Escape single-quotes inside the $filter literal per OData rules —
    // double them up. Graph rejects unescaped quotes with a 400.
    let escapeODataLiteral (s: string) = s.Replace("'", "''")

    let acquireGraphToken () =
        GraphState.acquireToken normalisedEndpoint

    let nonEmpty (s: string) =
        if String.IsNullOrWhiteSpace s then None else Some s

    interface IUserDirectory with
        member _.SearchUsers(query: string, take: int) = async {
            try
                let! ct = Async.CancellationToken
                let trimmed = query.Trim()

                // Minimum prefix length — Graph rate-limits aggressively
                // on single-char prefixes and the result set is too
                // broad to be useful anyway. The UI's debounce typically
                // suppresses this, but enforcing it server-side too
                // protects against a client that bypasses the debounce.
                if trimmed.Length < 2 then
                    return Ok []
                else
                    let! token = acquireGraphToken ()

                    let safeQuery = escapeODataLiteral trimmed

                    let filter =
                        sprintf
                            "startswith(displayName,'%s') or startswith(mail,'%s') or startswith(userPrincipalName,'%s')"
                            safeQuery
                            safeQuery
                            safeQuery

                    // `$count=true` is REQUIRED on the Users
                    // collection when `$filter` combines multiple
                    // `startswith` clauses with `or`. Without it, Graph
                    // applies only the first clause and silently returns
                    // an empty (or partial) array — the response is 200
                    // OK but the operator sees an empty dropdown when
                    // typing an email or UPN prefix. Per Graph "advanced
                    // query" docs, the trio is: `$count=true` +
                    // `ConsistencyLevel: eventual` header + the OR
                    // filter. The header was already set; the count
                    // param was the missing piece.
                    let url =
                        sprintf
                            "%s/v1.0/users?$count=true&$top=%d&$select=id,displayName,mail,userPrincipalName&$filter=%s"
                            normalisedEndpoint
                            take
                            (Uri.EscapeDataString filter)

                    use request = new HttpRequestMessage(HttpMethod.Get, url)
                    request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)
                    request.Headers.Add("ConsistencyLevel", "eventual")

                    let client = GraphState.getClient ()
                    let! response = client.SendAsync(request, ct) |> Async.AwaitTask

                    if not response.IsSuccessStatusCode then
                        let! body = response.Content.ReadAsStringAsync ct |> Async.AwaitTask

                        return
                            Error(
                                sprintf
                                    "directory unavailable: %d %s — %s"
                                    (int response.StatusCode)
                                    (if isNull response.ReasonPhrase then
                                         ""
                                     else
                                         response.ReasonPhrase)
                                    (if isNull body then
                                         ""
                                     else
                                         body.Substring(0, min 200 body.Length))
                            )
                    else
                        let! bodyStream = response.Content.ReadAsStreamAsync ct |> Async.AwaitTask

                        let! parsed =
                            JsonSerializer.DeserializeAsync<GraphUsersResponse>(bodyStream, jsonOptions, ct).AsTask()
                            |> Async.AwaitTask

                        let summaries =
                            if isNull (box parsed) || isNull (box parsed.value) then
                                []
                            else
                                parsed.value
                                |> Array.toList
                                |> List.choose (fun u ->
                                    match nonEmpty u.id with
                                    | None ->
                                        // Defensive — Graph always returns id, but
                                        // a malformed response is safer to drop
                                        // than to surface a blank-id row.
                                        None
                                    | Some uid ->
                                        let email =
                                            match nonEmpty u.mail with
                                            | Some _ as m -> m
                                            | None -> nonEmpty u.userPrincipalName

                                        Some {
                                            UserId = uid
                                            DisplayName = nonEmpty u.displayName
                                            Email = email
                                        })

                        return Ok summaries
            with
            | :? OperationCanceledException -> return Error "directory request cancelled"
            | ex -> return Error(sprintf "directory unavailable: %s" ex.Message)
        }

        member _.ResolveUsers(ids: string list) = async {
            // Reverse lookup via per-id Graph `GET /users/{id}` — NOT
            // `directoryObjects/getByIds`. With an *app-only* token (a
            // managed identity), `getByIds` requires `"Directory.Read.All"`
            // / `"User.Read.All"`, whereas the single-user read resolves
            // with the same `User.ReadBasic.All` that `SearchUsers`
            // already needs. Using `getByIds` therefore silently 403s
            // under the minimal permission and degrades every admin /
            // member table to raw GUIDs; the per-id read avoids the trap
            // (the cost is N small requests, bounded-concurrency below —
            // these tables are a handful of ids). Ids the directory
            // doesn't recognise (guests, deleted, non-Entra ids) return
            // 404 and are simply skipped — never surfaced as an error.
            try
                let! ct = Async.CancellationToken

                let distinctIds = ids |> List.choose nonEmpty |> List.distinct

                if List.isEmpty distinctIds then
                    return Ok []
                else
                    let! token = acquireGraphToken ()
                    let client = GraphState.getClient ()

                    // `Ok None` — id absent from the directory (404), skip.
                    // `Ok (Some s)` — resolved. `Error msg` — a hard
                    // failure (403 / 5xx / …), surfaced so it is logged
                    // rather than silently degrading to a raw id.
                    let resolveOne (id: string) = async {
                        let url =
                            sprintf
                                "%s/v1.0/users/%s?$select=id,displayName,mail,userPrincipalName"
                                normalisedEndpoint
                                (Uri.EscapeDataString id)

                        use request = new HttpRequestMessage(HttpMethod.Get, url)
                        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)

                        let! response = client.SendAsync(request, ct) |> Async.AwaitTask

                        if int response.StatusCode = 404 then
                            return Ok None
                        elif not response.IsSuccessStatusCode then
                            let! body = response.Content.ReadAsStringAsync ct |> Async.AwaitTask

                            return
                                Error(
                                    sprintf
                                        "directory unavailable: %d %s — %s"
                                        (int response.StatusCode)
                                        (if isNull response.ReasonPhrase then
                                             ""
                                         else
                                             response.ReasonPhrase)
                                        (if isNull body then
                                             ""
                                         else
                                             body.Substring(0, min 200 body.Length))
                                )
                        else
                            let! bodyStream = response.Content.ReadAsStreamAsync ct |> Async.AwaitTask

                            let! parsed =
                                JsonSerializer.DeserializeAsync<GraphUser>(bodyStream, jsonOptions, ct).AsTask()
                                |> Async.AwaitTask

                            if isNull (box parsed) then
                                return Ok None
                            else
                                match nonEmpty parsed.id with
                                | None -> return Ok None
                                | Some uid ->
                                    let email =
                                        match nonEmpty parsed.mail with
                                        | Some _ as m -> m
                                        | None -> nonEmpty parsed.userPrincipalName

                                    return
                                        Ok(
                                            Some {
                                                UserId = uid
                                                DisplayName = nonEmpty parsed.displayName
                                                Email = email
                                            }
                                        )
                    }

                    // Bounded concurrency — cap fan-out so a large team
                    // doesn't open dozens of simultaneous Graph requests.
                    let! results = Async.Parallel(distinctIds |> List.map resolveOne, maxDegreeOfParallelism = 8)

                    let firstError =
                        results
                        |> Array.tryPick (function
                            | Error e -> Some e
                            | _ -> None)

                    match firstError with
                    | Some err -> return Error err
                    | None ->
                        return
                            Ok(
                                results
                                |> Array.choose (function
                                    | Ok(Some s) -> Some s
                                    | _ -> None)
                                |> Array.toList
                            )
            with
            | :? OperationCanceledException -> return Error "directory request cancelled"
            | ex -> return Error(sprintf "directory unavailable: %s" ex.Message)
        }

        member _.NotifyInvitation(notification: InvitationNotification) = async {
            match config.SenderUserId with
            | None ->
                // The companion was wired without a mail-send mailbox.
                // Surface the reason so an operator inspecting logs can
                // either ignore it (invites still land via the pending-
                // store) or wire a sender id to enable email.
                return Error "notification disabled: EntraDirectoryConfig.SenderUserId not set"
            | Some sender ->
                try
                    let! ct = Async.CancellationToken
                    let! token = acquireGraphToken ()

                    let url = sprintf "%s/v1.0/users/%s/sendMail" normalisedEndpoint sender

                    use request = new HttpRequestMessage(HttpMethod.Post, url)
                    request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", token)
                    let payload = buildSendMailPayload notification

                    request.Content <- new StringContent(payload, Encoding.UTF8, "application/json")

                    let client = GraphState.getClient ()
                    let! response = client.SendAsync(request, ct) |> Async.AwaitTask

                    if response.IsSuccessStatusCode then
                        return Ok()
                    else
                        let! body = response.Content.ReadAsStringAsync ct |> Async.AwaitTask

                        return
                            Error(
                                sprintf
                                    "notification unavailable: %d %s — %s"
                                    (int response.StatusCode)
                                    (if isNull response.ReasonPhrase then
                                         ""
                                     else
                                         response.ReasonPhrase)
                                    (if isNull body then
                                         ""
                                     else
                                         body.Substring(0, min 200 body.Length))
                            )
                with
                | :? OperationCanceledException -> return Error "notification request cancelled"
                | ex -> return Error(sprintf "notification unavailable: %s" ex.Message)
        }

// ─── IAudienceDirectory implementation ───────────────────────────────

/// One page of a Graph collection: the members on it and the link to the
/// next page, if there is one.
let private readMembersPage (json: string) : (string * string option) list * string option =
    use document = JsonDocument.Parse json
    let root = document.RootElement

    let text (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String ->
            let s = value.GetString()
            if String.IsNullOrWhiteSpace s then None else Some(s.Trim())
        | _ -> None

    let members =
        match root.TryGetProperty "value" with
        | true, value when value.ValueKind = JsonValueKind.Array -> [
            for item in value.EnumerateArray() do
                // The cast segment returns users only; a page that still
                // carries another directory object (a device, a service
                // principal) is not a reader, whatever the cast said.
                let isUser =
                    match text item "@odata.type" with
                    | Some kind -> kind.Equals("#microsoft.graph.user", StringComparison.OrdinalIgnoreCase)
                    | None -> true

                match isUser, text item "id" with
                | true, Some id -> id, text item "mail"
                | _ -> ()
          ]
        | _ -> []

    members, text root "@odata.nextLink"

/// Graph-backed `IAudienceDirectory`: the current users in a set of groups,
/// nested groups included, each with the mailbox address Graph holds for it.
///
/// One request per group page (`transitiveMembers`, cast to users, 999 to a
/// page), following `@odata.nextLink` to the end. A user in two of the groups
/// is returned once. A user with no `mail` has no mailbox to send to and is
/// left out — a user principal name is a sign-in name, not an address.
/// Nothing is cached: every call reads the groups as they are now. Any page
/// that fails fails the whole read, so a partial audience is never returned.
///
/// `http` and `token` are the transport and the bearer token; `create*`
/// below supply the process-wide client and the managed identity's token.
type EntraDirectoryAudience(config: EntraDirectoryConfig, http: HttpClient, token: unit -> Async<string>) =
    let normalisedEndpoint = config.GraphEndpoint.TrimEnd('/')

    /// A read that runs away (a link that never ends) is refused, not followed.
    [<Literal>]
    let MaxPages = 1000

    let readGroup (bearer: string) (groupId: string) : Async<Result<(string * string option) list, string>> = async {
        let! ct = Async.CancellationToken

        let first =
            sprintf
                "%s/v1.0/groups/%s/transitiveMembers/microsoft.graph.user?$count=true&$top=999&$select=id,mail"
                normalisedEndpoint
                (Uri.EscapeDataString groupId)

        let rec page (url: string) (pages: int) (found: (string * string option) list) = async {
            if pages >= MaxPages then
                return
                    Error(sprintf "directory unavailable: group %s had more than %d pages of members" groupId MaxPages)
            else
                use request = new HttpRequestMessage(HttpMethod.Get, url)
                request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", bearer)
                // The cast to users is an advanced query.
                request.Headers.Add("ConsistencyLevel", "eventual")

                let! response = http.SendAsync(request, ct) |> Async.AwaitTask
                let! body = response.Content.ReadAsStringAsync ct |> Async.AwaitTask

                if not response.IsSuccessStatusCode then
                    return
                        Error(
                            sprintf
                                "directory unavailable: group %s answered %d %s — %s"
                                groupId
                                (int response.StatusCode)
                                (if isNull response.ReasonPhrase then
                                     ""
                                 else
                                     response.ReasonPhrase)
                                (if isNull body then
                                     ""
                                 else
                                     body.Substring(0, min 200 body.Length))
                        )
                else
                    let members, next = readMembersPage body

                    match next with
                    | Some link -> return! page link (pages + 1) (found @ members)
                    | None -> return Ok(found @ members)
        }

        return! page first 0 []
    }

    interface IAudienceDirectory with
        member _.GroupMembers(groupIds: string list) = async {
            try
                let groups =
                    groupIds
                    |> List.filter (String.IsNullOrWhiteSpace >> not)
                    |> List.map _.Trim()
                    |> List.distinct

                if List.isEmpty groups then
                    return Ok []
                else
                    let! bearer = token ()

                    let rec readAll (remaining: string list) (found: (string * string option) list) = async {
                        match remaining with
                        | [] -> return Ok found
                        | groupId :: rest ->
                            match! readGroup bearer groupId with
                            | Error reason -> return Error reason
                            | Ok members -> return! readAll rest (found @ members)
                    }

                    match! readAll groups [] with
                    | Error reason -> return Error reason
                    | Ok members ->
                        return
                            Ok(
                                members
                                |> List.choose (fun (id, mail) ->
                                    mail |> Option.map (fun email -> { UserId = id; Email = email }))
                                |> List.distinctBy _.UserId
                            )
            with
            | :? OperationCanceledException -> return Error "directory request cancelled"
            | ex -> return Error(sprintf "directory unavailable: %s" ex.Message)
        }

// ─── Public entry points ─────────────────────────────────────────────

/// Construct an `IUserDirectory` from an explicit
/// `EntraDirectoryConfig`. The underlying Graph HTTP client is lazily
/// initialised on the first `SearchUsers` / `NotifyInvitation` call;
/// no startup work, no eager auth probe.
let create (config: EntraDirectoryConfig) : IUserDirectory =
    EntraDirectoryUserDirectory config :> IUserDirectory

/// Default-cloud convenience — equivalent to
/// `create EntraDirectoryConfig.defaults`. Suitable for any deployment
/// targeting the commercial Microsoft Graph cloud
/// (`https://graph.microsoft.com`). `NotifyInvitation` is disabled
/// (returns `Error`) because no `SenderUserId` is supplied; use
/// `create` with `{ EntraDirectoryConfig.defaults with SenderUserId = Some "<oid>" }`
/// or `fromEnv` when invitation emails are wanted.
let fromManagedIdentity () : IUserDirectory = create EntraDirectoryConfig.defaults

/// The `IAudienceDirectory` over the same Graph endpoint and managed
/// identity as `create`. Needs `"GroupMember.Read.All"` granted to the
/// identity beside `User.ReadBasic.All`; see the README.
let createAudience (config: EntraDirectoryConfig) : IAudienceDirectory =
    let endpoint = config.GraphEndpoint.TrimEnd('/')

    EntraDirectoryAudience(config, GraphState.getClient (), (fun () -> GraphState.acquireToken endpoint))
    :> IAudienceDirectory

/// The `IAudienceDirectory` over a transport and a token source the caller
/// supplies — a proxy, a national cloud's client, or a stub in a test.
let createAudienceWith (config: EntraDirectoryConfig) (http: HttpClient) (token: unit -> Async<string>) =
    EntraDirectoryAudience(config, http, token) :> IAudienceDirectory

/// Environment-driven factory. Reads:
///
/// * `TOOLUP_ENTRA_DIRECTORY_ENABLED` — `1` / `true` to opt in.
/// * `TOOLUP_ENTRA_DIRECTORY_GRAPH_ENDPOINT` — Graph base URL override
///   (defaults to commercial cloud).
/// * `TOOLUP_ENTRA_DIRECTORY_SENDER_OID` — Entra `oid` of the mailbox
///   that outbound `NotifyInvitation` emails are sent FROM. When unset
///   the companion's `NotifyInvitation` returns `Error` and the
///   team-invite handler skips the email step (pending-store entry
///   still lands).
///
/// Returns `None` when neither `_ENABLED` is `1` nor `_GRAPH_ENDPOINT`
/// is set — composition roots that read this should fall back to
/// wiring the typeahead without a directory companion (the SDK
/// handler short-circuits to `Ok []` and the UI degrades gracefully).
let fromEnv () : IUserDirectory option =
    // Read through the key, so `yes` / `on` / `True` enable it exactly as
    // the generated reference says they do, and a typo reads as off.
    let enabled =
        let key = ConfigKeys.key ConfigKeys.Names.entraDirectoryEnabled
        ConfigKeys.ConfigKey.readPermissiveBool key (Environment.GetEnvironmentVariable key.EnvVar |> Option.ofObj)

    let explicitEndpoint =
        match Environment.GetEnvironmentVariable ConfigKeys.Names.entraDirectoryGraphEndpoint with
        | null
        | "" -> None
        | url -> Some url

    let senderOid =
        match Environment.GetEnvironmentVariable ConfigKeys.Names.entraDirectorySenderOid with
        | null
        | "" -> None
        | v -> Some v

    let baseEndpoint =
        explicitEndpoint
        |> Option.defaultValue EntraDirectoryConfig.defaults.GraphEndpoint

    match enabled, explicitEndpoint with
    | false, None -> None
    | _ ->
        Some(
            create {
                GraphEndpoint = baseEndpoint
                SenderUserId = senderOid
            }
        )

// ─── Portability audit (the six rules) ──────────────────────────────
//
// 1. Identity by value — `IUserDirectory.SearchUsers`, `NotifyInvitation`
//    and `IAudienceDirectory.GroupMembers` operate over plain records /
//    strings.
// 2. Async at every boundary — every method returns `Async<_>`; HTTP
//    Tasks bridged via `Async.AwaitTask`.
// 3. Retry as data — none expressed by this companion. The Graph
//    `HttpClient` could be wrapped in a Polly retry handler by the
//    composition root if needed; the companion stays a pure
//    pass-through so failure modes surface as `Error` strings the
//    caller (the team-invite handler or the typeahead UI) can render
//    or swallow as appropriate.
// 4. Stateless between calls — the cached HttpClient + TokenCredential
//    are shared across calls; no per-call state survives. Distributed-
//    safe: every node with the same managed identity / app role
//    produces identical results.
// 5. No cross-shard ordering — Graph returns results in its own natural
//    order; the UI sorts by displayName for stable rendering. Mail
//    delivery ordering is the SMTP / Graph mailer's concern.
// 6. Precision at the lower bound — N/A; `IUserDirectory` has no
//    timing semantics.