// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Auth

/// Opaque server-request context handed to `IAuthProvider` impls.
/// It replaced an `obj` parameter on `GetUser` / `ValidateRequest`,
/// which forced every impl to repeat `ctx :?> HttpContext` and gave
/// external impls no help with the cast. The underlying value on the server tier is a
/// `Microsoft.AspNetCore.Http.HttpContext`; Core declares the wrapper
/// so the interface can live in the shared (Fable-compatible) layer
/// without referencing `Microsoft.AspNetCore.*`. Construct via
/// `ToolUp.Platform.RequestContextBuilder.ofHttpContext` (server
/// tier).
type RequestContext = RequestContext of obj

module RequestContext =
    /// Unwrap the boxed value. Server-tier impls cast to `HttpContext`
    /// once on entry to `GetUser` / `ValidateRequest`; the wrapper
    /// exists to keep the cast localised to one site per impl rather
    /// than scattered through Core. Callers MUST treat the inner
    /// value as opaque — the wrapper's `obj` payload is reserved for
    /// the matching tier's `ofX` constructor (e.g.
    /// `RequestContextBuilder.ofHttpContext` boxes an
    /// `HttpContext`); other server tiers may box other shapes.
    let inline value (RequestContext o) = o

    /// Package-level wrap. Used by server-tier constructors to box
    /// the matching transport value (e.g. `HttpContext`) into a
    /// `RequestContext`. The DU constructor is not marked `private`
    /// because the wrapper type and its sole producer site live in
    /// different assemblies (Core declares the type; the
    /// `ToolUp.Platform.Server` assembly's `RequestContextBuilder`
    /// provides the only canonical construction path), and F# DU
    /// `private` cannot cross assembly boundaries without
    /// `InternalsVisibleTo` plumbing the SDK avoids. Discipline
    /// remains: tests / external impls SHOULD construct via
    /// `RequestContextBuilder.ofHttpContext`, not by directly
    /// invoking the case constructor.
    let inline pkg (boxedValue: obj) : RequestContext = RequestContext boxedValue

/// How the deployment admitted a principal. Every provider and
/// every path admits a `Member` unless the deployment opts in to a
/// publication audience (`ClaimMapping.PublicationReaders`): a principal the
/// member rule (`ClaimMapping.RequiredRoles`) refuses but a publication-reader
/// role admits is a `PublicationReader`. Such a principal is NOT an app user:
/// it may read the `Publication` pages whose readers it holds, and every other
/// surface refuses it (the API, the assistant, module routes, every other
/// gated page).
[<RequireQualifiedAccess>]
type PrincipalAdmission =
    /// An app user — the default everywhere.
    | Member
    /// Admitted to publication pages only.
    | PublicationReader

/// Represents an authenticated user — provider-agnostic.
/// No provider-specific fields (org_id, org_role, JWT claims) leak into this type.
type AuthenticatedUser = {
    UserId: UserId
    DisplayName: string
    Email: string option
    /// Optional provider-supplied tenant id.
    ///
    /// **Reserved / unpopulated by every first-party provider.** The
    /// shipped providers (OIDC, Header, StaticJwt, Clerk) all leave this
    /// `None`; tenant/team isolation is carried by the SDK's
    /// `StorageScope` resolver keyed off `UserId` + team membership, not
    /// off this field (GP 4). Do **not** treat `TenantId` as an
    /// isolation boundary in a consumer — a downstream check that
    /// branches on it as a tenant key fails *open* against first-party
    /// providers (the field is always `None`, so the "wrong tenant"
    /// branch is never taken). A custom provider that genuinely carries
    /// a verified tenant claim may populate it, but the SDK's own
    /// isolation never reads it. (Auth-core audit, Scope-isolation
    /// Finding 5 — documented rather than populated, since populating it
    /// would imply an isolation guarantee the SDK does not enforce here.)
    TenantId: string option
    /// API roles — what `[<RequiresRole "…">]` (`IAuthContext.HasRole`)
    /// reads, and what a `ScopeGated` page audience reads too. A provider
    /// puts a role here only when the deployment grants it as an API role.
    /// For the OIDC provider's directory mapping that means a mapped role
    /// named in `ClaimMapping.ApiRoleGrants`; every other
    /// mapped role lands in `DirectoryRoles` instead.
    Roles: string list
    /// Roles and groups the identity provider's directory
    /// asserted (the OIDC provider's `ClaimMapping.RolesClaim` /
    /// `GroupsClaim`, after `GroupAliases`). They satisfy `ScopeGated`
    /// page audiences (they ride into `AccessContext.TokenRoles`) and
    /// NOTHING ELSE: no `[<RequiresRole>]` gate reads them, so whoever
    /// administers the directory decides who reads published content
    /// without being able to grant API privilege. Empty for every
    /// provider that maps no directory claim.
    DirectoryRoles: string list
    /// `Member` unless the deployment's publication audience
    /// admitted this principal as a `PublicationReader` (see
    /// `PrincipalAdmission`). Every provider that maps no publication
    /// audience leaves it `Member`.
    Admission: PrincipalAdmission
}

module AuthenticatedUser =
    /// Anonymous/unauthenticated user
    let anonymous = {
        UserId = UserId "anonymous"
        DisplayName = "Anonymous"
        Email = None
        TenantId = None
        Roles = []
        DirectoryRoles = []
        Admission = PrincipalAdmission.Member
    }

    let isAnonymous (user: AuthenticatedUser) = user.UserId = UserId "anonymous"

    /// The roles a page audience reads for `user`: its API
    /// roles and its directory roles, de-duplicated. The input to
    /// `AccessContext.tokenRolesFor`; never an input to `HasRole`.
    let pageRoles (user: AuthenticatedUser) : string list =
        List.distinct (user.Roles @ user.DirectoryRoles)

/// Server-side authentication provider interface.
/// Implementations extract and validate user identity from HTTP requests.
/// The SDK owns team management, roles, and permissions — auth providers
/// supply identity only ("prove this user is who they say they are").
type IAuthProvider =
    /// Extract the authenticated user from the current request context.
    /// Returns `anonymous` if no credentials are present. Lenient contract —
    /// use `ValidateRequest` when strict validation is required.
    ///
    /// `ctx` is a `RequestContext` newtype wrapping the underlying
    /// server-tier value (`HttpContext` on ASP.NET Core). Server-tier
    /// impls unwrap with `RequestContext.value` then cast at the
    /// entry point — one cast site per impl, not scattered. The
    /// wrapper keeps the cast localised; external impls inherit the
    /// pattern by reading the contract from this signature alone.
    abstract GetUser: ctx: RequestContext -> Async<AuthenticatedUser>

    /// Validate the request and return the authenticated user or a reason
    /// string on failure. Strict contract: returns `Error` on missing /
    /// invalid / expired credentials. Used by authenticated scope resolvers
    /// to enforce login requirements.
    ///
    /// See `GetUser` for the `RequestContext` contract.
    abstract ValidateRequest: ctx: RequestContext -> Async<Result<AuthenticatedUser, string>>

    /// Capability signal: does this provider establish identity by
    /// *cryptographic proof* (a verified JWT signature, a validated OIDC
    /// token, mTLS, etc.) rather than by trusting an unauthenticated
    /// request header at face value?
    ///
    /// **Fail-closed contract.** The startup auth-mode validator
    /// (`HeaderAuthProviderModeValidator`, registered as `header-auth-mode`)
    /// refuses to boot an auth-requiring deployment whose composed provider
    /// reports `false`, unless the operator sets the
    /// `ServerConfig.RiskAcknowledgements.AcceptHeaderAuthWhenAuthRequired` escape hatch
    /// (intended for behind-mTLS deployments where a verified-identity
    /// proxy strips and re-injects the identity header). The check reads
    /// this capability rather than the concrete type, so a subclass /
    /// wrapper / hand-rolled header-trusting provider can no longer evade
    /// the gate the way the old `GetType() = typeof<HeaderAuthProvider>`
    /// check let it (Auth-core audit, Mode-gating Finding 3).
    ///
    /// **A new member with no default — every implementer MUST decide.**
    /// This is deliberate: identity verification is a security property
    /// no provider should acquire by omission. A provider that genuinely
    /// proves identity returns `true`; one that trusts ambient request
    /// data (a header, a query param) returns `false`. A decorator
    /// delegates to its inner provider's value. The shipped first-party
    /// providers are wired accordingly (OIDC / Entra / StaticJwt = `true`;
    /// `HeaderAuthProvider` = `false`).
    ///
    /// External `IAuthProvider` implementers: this is a source-breaking
    /// interface widen — you must add this member. See
    /// `docs/migrations/wave19-unverified-auth-provider-gate.md`. If your
    /// provider verifies identity cryptographically, return `true`; if it
    /// trusts a header, return `false` and run behind a verified proxy
    /// (with the escape hatch) or migrate to a verifying provider.
    abstract IsCryptographicallyVerified: bool

/// Where the credential an `IAuthProvider` accepted travelled on the request.
[<RequireQualifiedAccess>]
type CredentialCarrier =
    /// A request header: `Authorization` for a bearer token, or the custom
    /// header a provider is configured to read.
    | Header of name: string
    /// A cookie, by name.
    | Cookie of name: string

/// The credential an `IAuthProvider` accepted for a request, stamped by the
/// provider that validated it. It never holds the credential: `Identity` is
/// the token's `jti` when it is a JWT carrying one, and otherwise a SHA-256
/// of the raw value, so the same credential yields the same identity however
/// it arrived and nothing in it can be presented as a credential.
///
/// The session registry derives the request's session from this stamp and
/// from nothing else; it never reads a header or a cookie itself. A provider
/// that does not stamp has no sessions recorded or revoked for its
/// principals. Stamp only a credential that is one sign-in: a password
/// presented on every request (HTTP `Basic`) is not a session and is never
/// stamped.
type AcceptedCredential = {
    Identity: string
    Carrier: CredentialCarrier
}

module AcceptedCredential =
    /// The `HttpContext.Items` key the stamp is held under.
    [<Literal>]
    let ItemsKey = "ToolUp.AcceptedCredential"

#if !FABLE_COMPILER
    let private sha256Hex (material: string) : string =
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes material)
        |> Array.map _.ToString("x2")
        |> String.concat ""

    /// A JWT's `jti`, read without validation: the provider stamping the
    /// credential has already validated it, and the claim is read only so
    /// that the identity is the token's own rather than its serialisation.
    let private jtiOf (token: string) : string option =
        match token.Split '.' with
        | [| _; payload; _ |] ->
            match Base64Url.tryDecode payload with
            | None -> None
            | Some bytes ->
                try
                    use doc = System.Text.Json.JsonDocument.Parse(System.ReadOnlyMemory bytes)

                    match doc.RootElement.TryGetProperty "jti" with
                    | true, el when el.ValueKind = System.Text.Json.JsonValueKind.String ->
                        match el.GetString() with
                        | null
                        | "" -> None
                        | jti -> Some jti
                    | _ -> None
                with _ ->
                    None
        | _ -> None

    /// The identity of a raw credential: `jti:<jti>` for a JWT carrying
    /// one, else `raw:<SHA-256 hex>`.
    let identityOf (credential: string) : string =
        match jtiOf credential with
        | Some jti -> "jti:" + jti
        | None -> "raw:" + sha256Hex credential

    /// Record on the request that the provider accepted `credential`, carried
    /// by `carrier`. Call it only once the credential has been validated; the
    /// credential itself is hashed here and never stored.
    let stamp
        (items: System.Collections.Generic.IDictionary<obj, obj>)
        (carrier: CredentialCarrier)
        (credential: string)
        =
        items[box ItemsKey] <-
            box {
                Identity = identityOf credential
                Carrier = carrier
            }

    /// The credential a provider accepted for this request, when one stamped.
    let ofItems (items: System.Collections.Generic.IDictionary<obj, obj>) : AcceptedCredential option =
        match items.TryGetValue(box ItemsKey) with
        | true, (:? AcceptedCredential as accepted) -> Some accepted
        | _ -> None
#endif