module ToolUp.Platform.Jobs.NotificationAddressBook

open System
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra

// ─── SDK-default implementations ─────────────────────────────────
//
// Two implementations ship out-of-the-box:
//
//   * `NoOpNotificationAddressBook` — every lookup returns
//     `None` / `[]`. Registered as the default when no other impl is
//     supplied, so apps that haven't enabled transactional sinks pay
//     zero runtime cost. Sinks running against this fall back to
//     `SinkResult.Skipped "no_address_for_user"` per recipient,
//     which the dispatcher logs at Debug.
//
//   * `BlobBackedNotificationAddressBook` — looks up
//     `_platform/contacts/{scopeId}/{userId}.json` and round-trips
//     the persisted `UserContact` shape via `FableConverters`.
//     Apps populate the directory through their own user-management
//     flows (an admin UI, a CSV import tool, an authenticated
//     "save my email" flow); the SDK ships no write-side surface
//     beyond this read-side default.
//
// Both resolve a `RecipientId`. The `External` arm resolves through an
// optionally-composed `IExternalContactStore`, and is CONSENT-GATED: a
// contact with no live `OptInRecord` for the channel being resolved
// returns `None` even when its record holds a perfectly good address.
// That asymmetry is the point - an address is not permission to use it.
//
// Both answer `ResolveEmail` for a `User` recipient from
// `RunScopedAddresses` first: an address a caller read from a directory
// for one send, lent for exactly that send, and never stored.
//
// Real production deployments swap in a directory-driven impl
// (LDAP, Okta, Azure AD) by registering a custom
// `INotificationAddressBook` against DI — same pattern as
// substituting `IBlobStorage` for cloud storage.

/// Reserved blob name for a user's persisted contact record. The
/// container is `_platform`; this nested path keeps each scope's
/// contacts in their own logical folder so admin tooling (future) can
/// list-by-prefix.
let private contactPath (scopeId: string) (userId: string) =
    DocPath.ofString $"contacts/{scopeId}/{userId}.json"

/// `INotificationAddressBook` that knows about no contacts. The
/// SDK's safe default — registered automatically when the deployment
/// hasn't supplied a more useful implementation. Sinks running
/// against this `Skipped`-on-every-recipient; deployments that wired
/// up sinks but forgot the address book see `[Debug]` logs from the
/// dispatcher pointing at the gap.
type NoOpNotificationAddressBook() =
    interface INotificationAddressBook with
        // An address a caller lent for one send is still an address it lent.
        member _.ResolveEmail(recipient, scopeId) = async { return RunScopedAddresses.tryEmail (recipient, scopeId) }
        member _.ResolvePhone(_, _) = async { return None }
        member _.ResolvePushTokens(_, _) = async { return [] }
        member _.ResolveWhatsApp(_, _) = async { return None }

/// `INotificationAddressBook` backed by `IBlobStorage`. Reads
/// `_platform/contacts/{scopeId}/{userId}.json` per lookup. Missing
/// blobs return the empty contact (which surfaces as `None` /
/// `[]` from `Resolve*`). A record that cannot be read or decoded
/// ALSO returns the empty contact — by decision: a lookup is not
/// authority, and an unresolvable address skips that one send rather
/// than failing the dispatch — but it is logged at `Warn` (and an
/// undecodable one set aside by the store) so it never masquerades as
/// a "no address" miss.
///
/// Stateless across calls (portability rule 4). A future caching layer
/// would wrap this rather than mutate it. Async at every boundary
/// (portability rule 2).
type BlobBackedNotificationAddressBook
    (storage: IBlobStorage, logger: ILogger option, externalContacts: IExternalContactStore option) =

    let logWarn (message: string) =
        match logger with
        | Some l -> l.Warn message
        | None -> ()

    let docs =
        let storeLogger =
            logger
            |> Option.defaultWith (fun () -> ToolUp.Platform.Config.ConsoleLogger.ConsoleLogger() :> ILogger)

        BlobDocumentStore<UserContact>(storage, BlobCodec.json<UserContact>, storeLogger)

    let readContact (scopeId: string) (userId: string) : Async<UserContact> = async {
        match! docs.Read(ScopeKey.platform, contactPath scopeId userId) with
        // A `"null"` payload decodes to a null reference: no contact.
        | Ok(Some contact) when not (isNull (box contact)) -> return contact
        | Ok _ -> return UserContact.empty userId
        | Error e ->
            logWarn
                $"[NotificationAddressBook] contact unavailable scope=%s{scopeId} user=%s{userId}: {BlobMapStoreError.describe e}"

            return UserContact.empty userId
    }

    /// Read an external contact, if an external address book is
    /// composed at all. A deployment with `FeatureMode.Disabled`
    /// resolves every external recipient to `None` - the same answer a
    /// contact with no consent gets, and the correct one: with no store
    /// there is no consent record, and with no consent record there is
    /// no lawful basis.
    let readExternal (scopeId: string) (contactId: string) : Async<ExternalContact option> = async {
        match externalContacts with
        | None -> return None
        | Some store ->
            let! result = store.Get(scopeId, contactId)

            match result with
            | Ok contact -> return Some contact
            | Error ExternalContactError.NotFound -> return None
            | Error error ->
                logWarn
                    $"[NotificationAddressBook] external contact read failed scope=%s{scopeId} contact=%s{contactId}: %s{ExternalContactError.describe error}"

                return None
    }

    /// The consent gate. Yields the contact ONLY when it carries a live
    /// opt-in for `channel`; an expired opt-in reads exactly like an
    /// absent one.
    let readConsented
        (scopeId: string)
        (contactId: string)
        (channel: NotificationKind.SinkKind)
        : Async<ExternalContact option> =
        async {
            let! contact = readExternal scopeId contactId
            return contact |> Option.filter (ExternalContact.hasLiveOptIn DateTime.UtcNow channel)
        }

    /// The shape with no external address book composed, so
    /// every `External` recipient resolves to nothing. An explicit
    /// secondary constructor rather than an optional parameter, because
    /// an optional parameter folds both forms into one widened
    /// constructor and the public-API approval gate reads that as the
    /// REMOVAL of the two-argument form.
    new(storage: IBlobStorage, logger: ILogger option) = BlobBackedNotificationAddressBook(storage, logger, None)

    interface INotificationAddressBook with
        member _.ResolveEmail(recipient, scopeId) = async {
            match recipient with
            | RecipientId.User userId ->
                match RunScopedAddresses.tryEmail (recipient, scopeId) with
                | Some lent -> return Some lent
                | None ->
                    let! contact = readContact scopeId userId.Value
                    return contact.Email
            | RecipientId.External contactId ->
                let! contact = readConsented scopeId contactId NotificationKind.SinkKind.Email

                let address =
                    contact
                    |> Option.bind _.OptionalEmailAddress
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)

                return
                    address
                    |> Option.map (fun address -> {
                        Address = address
                        DisplayName =
                            contact
                            |> Option.map _.DisplayName
                            |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    })
        }

        member _.ResolvePhone(recipient, scopeId) = async {
            match recipient with
            | RecipientId.User userId ->
                let! contact = readContact scopeId userId.Value
                return contact.Phone
            | RecipientId.External contactId ->
                let! contact = readConsented scopeId contactId NotificationKind.SinkKind.Sms

                return
                    contact
                    |> Option.bind _.OptionalPhoneNumber
                    |> Option.filter (String.IsNullOrWhiteSpace >> not)
                    |> Option.map (fun number -> { E164 = number })
        }

        member _.ResolvePushTokens(recipient, scopeId) = async {
            match recipient with
            | RecipientId.User userId ->
                let! contact = readContact scopeId userId.Value
                return contact.PushTokens
            | RecipientId.External _ ->
                // An external contact has no device registration in the
                // shipped model: push is a channel you opt into from
                // inside an app you installed, and a recipient who never
                // installed the app has no token to hold. `[]` rather
                // than a raise keeps the sink's existing skip path the
                // one that handles it.
                return []
        }

        member _.ResolveWhatsApp(recipient, scopeId) = async {
            match recipient with
            | RecipientId.User _ ->
                // The persisted `UserContact` carries no WhatsApp
                // number: a user recipient has nothing to
                // resolve until a user profile grows one. `None` is the
                // same skip every other no-address recipient takes.
                return None
            | RecipientId.External contactId ->
                let! contact = readConsented scopeId contactId NotificationKind.SinkKind.WhatsApp

                // `OptionalWhatsAppNumber` is set only when it differs from
                // the phone number, so a contact without one is reached on
                // WhatsApp at its phone number, under the WhatsApp consent.
                let present (number: string option) =
                    number |> Option.filter (String.IsNullOrWhiteSpace >> not)

                return
                    contact
                    |> Option.bind (fun c ->
                        present c.OptionalWhatsAppNumber
                        |> Option.orElse (present c.OptionalPhoneNumber))
        }

/// Persist a `UserContact` for `(userId, scopeId)` so the blob-backed
/// address book picks it up on next lookup. Exposed as a helper
/// (rather than a write member on the interface) because the SDK ships
/// no ToolUp.Remoting admin surface for it — apps writing to the
/// address book do so server-side from their own user-profile flow.
let saveContact (storage: IBlobStorage) (scopeId: string) (contact: UserContact) : Async<Result<unit, string>> = async {
    let path = contactPath scopeId contact.UserId.Value

    let! result =
        storage.Upload(ScopeKey.PlatformContainer, DocPath.value path, BlobCodec.json<UserContact>.Encode contact)

    return
        match result with
        | Ok _ -> Ok()
        | Error msg -> Error msg
}