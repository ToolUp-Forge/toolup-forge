module ToolUp.Platform.Tests.InProcess.ServiceAccountStoreTests

open System
open System.IO
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Testing

// ─── BlobServiceAccountStore — contract binding (Phase 527) ──────────
//
// Binds the `IServiceAccountStore` contract pack to the default
// blob-backed impl over `LocalFileStorage` rooted in a fresh temp
// directory per factory call, mirroring `ShareTokenStoreTests`.
//
// The on-disk assertions below are deliberately NOT in the contract
// pack: "the secret is not in the bytes" is only checkable by something
// that can see the bytes, and a distributed implementation's storage is
// not a directory. The pack asserts the property the interface can
// promise (no returned record carries the secret); this binding asserts
// the property THIS implementation can be held to (no persisted byte
// does either).

let private freshRoot () = TempDir.forRun "serviceaccount-tests"

let tests =
    let factory () =
        let storage = LocalFileStorage.LocalFileStorage((freshRoot ()).Path) :> IBlobStorage
        let store = ServiceAccountStore.create storage (NoOpAuditLog()) Logger.silent
        let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
        store, "team-a-" + suffix, "team-b-" + suffix

    IServiceAccountStoreContract.tests "BlobServiceAccountStore" factory

let pureTests = IServiceAccountStoreContract.pureTests

let persistenceTests =
    testList "BlobServiceAccountStore — persistence" [

        testCaseAsync "no persisted byte anywhere under the root contains the minted secret"
        <| async {
            use root = freshRoot ()
            let storage = LocalFileStorage.LocalFileStorage(root.Path) :> IBlobStorage
            let store = ServiceAccountStore.create storage (NoOpAuditLog()) Logger.silent
            let scopeId = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let! account =
                store.Create {
                    DisplayName = "ci"
                    ScopeId = scopeId
                    Permissions = Map.ofList [ "reports", [ ModulePermission.Read ] ]
                    CreatedBy = "alice"
                }

            let account =
                match account with
                | Ok a -> a
                | Error e -> failtestf "create failed: %A" e

            let! minted =
                store.MintToken {
                    AccountId = account.AccountId
                    ScopeId = scopeId
                    DisplayName = "deploy-key"
                    IssuedBy = "alice"
                    ExpiresAt = None
                }

            let secret =
                match minted with
                | Ok m -> m.Secret
                | Error e -> failtestf "mint failed: %A" e

            // Read every file under the storage root, not just the ones
            // we expect to exist. The point of the test is to catch a
            // secret written somewhere nobody thought about — a log
            // spill, an index blob, a future cache — so enumerating what
            // we already know about would defeat it.
            let offenders =
                Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
                |> Seq.filter (fun path -> File.ReadAllText(path).Contains secret)
                |> List.ofSeq

            Expect.isEmpty
                offenders
                "the mint response is the ONLY exposure of the secret — nothing on disk may contain it"

            // And prove the probe can fail: the same sweep for a value
            // that IS persisted must find it. Without this the test
            // passes just as happily against a broken enumerator, an
            // empty directory, or a secret that was never minted.
            let accountIdHits =
                Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
                |> Seq.filter (fun path -> File.ReadAllText(path).Contains account.AccountId)
                |> List.ofSeq

            Expect.isNonEmpty
                accountIdHits
                "control: the account id IS persisted, so a sweep that finds nothing is measuring nothing"
        }

        testCaseAsync "a token surviving a fresh store instance over the same storage still validates"
        <| async {
            use root = freshRoot ()
            let storage = LocalFileStorage.LocalFileStorage(root.Path) :> IBlobStorage
            let scopeId = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let minting = ServiceAccountStore.create storage (NoOpAuditLog()) Logger.silent

            let! account =
                minting.Create {
                    DisplayName = "ci"
                    ScopeId = scopeId
                    Permissions = Map.ofList [ "reports", [ ModulePermission.Read ] ]
                    CreatedBy = "alice"
                }

            let account =
                match account with
                | Ok a -> a
                | Error e -> failtestf "create failed: %A" e

            let! minted =
                minting.MintToken {
                    AccountId = account.AccountId
                    ScopeId = scopeId
                    DisplayName = "deploy-key"
                    IssuedBy = "alice"
                    ExpiresAt = None
                }

            let secret =
                match minted with
                | Ok m -> m.Secret
                | Error e -> failtestf "mint failed: %A" e

            // A SECOND store instance — the portability rule-4 property:
            // nothing authority-bearing is held between calls, so a
            // different node validates the same token identically.
            let validating = ServiceAccountStore.create storage (NoOpAuditLog()) Logger.silent
            let! result = validating.ValidateToken secret

            match result with
            | Ok principal -> Expect.equal principal.AccountId account.AccountId "a second instance resolves it"
            | Error e -> failtestf "a second store instance could not validate the token: %A" e
        }

        // Each guarded write acts only on an account declaring what it was
        // given; otherwise it writes nothing and answers the account it read.
        for storageName, storageOver in
            [
                "conditional writes", (fun (blobs: InMemoryBlobStorage) -> blobs :> IBlobStorage)
                "no conditional writes", (fun blobs -> WriteRefusingBlobStorage(blobs, fun _ -> false))
            ] do
            let reports = Map.ofList [ "reports", [ ModulePermission.Read ] ]
            let other = Map.ofList [ "reports", [ ModulePermission.Write ] ]

            let withAccount status = async {
                let store =
                    ServiceAccountStore.create (storageOver (InMemoryBlobStorage())) (NoOpAuditLog()) Logger.silent

                let guarded =
                    match store with
                    | :? IGuardedServiceAccountStore as guarded -> guarded
                    | _ -> failtest "the built-in store offers the guarded writes"

                let! created =
                    store.Create {
                        DisplayName = "ci"
                        ScopeId = "team-a"
                        Permissions = reports
                        CreatedBy = "alice"
                    }

                let account = Expect.wantOk created "created"
                let! set = store.SetStatus("team-a", account.AccountId, status, UserId "alice")
                return store, guarded, Expect.wantOk set "status set"
            }

            let mintOn scopeId accountId : ServiceAccountTokenMintRequest = {
                AccountId = accountId
                ScopeId = scopeId
                DisplayName = "deploy-key"
                IssuedBy = "alice"
                ExpiresAt = None
            }

            testCaseAsync $"a guarded mint acts only on the declared permissions, over {storageName}"
            <| async {
                let! store, guarded, account = withAccount ServiceAccountStatus.Active
                let request = mintOn "team-a" account.AccountId

                let! refused = guarded.MintTokenIfDeclared(request, other)
                Expect.equal refused (Ok(Error account)) "answers the account as it stands"
                let! none = store.ListTokens("team-a", account.AccountId)
                Expect.isEmpty none "nothing was minted"

                let! minted = guarded.MintTokenIfDeclared(request, reports)
                let minted = Expect.wantOk (Expect.wantOk minted "no fault") "declared as given"
                Expect.equal minted.Record.ScopeSnapshot reports "the snapshot is what was declared"
                let! principal = store.ValidateToken minted.Secret
                Expect.equal (principal |> Result.map _.Permissions) (Ok reports) "the token works"
            }

            testCaseAsync $"a guarded enable acts only on the declared permissions, over {storageName}"
            <| async {
                let! store, guarded, account = withAccount ServiceAccountStatus.Disabled

                let! refused = guarded.EnableIfDeclared("team-a", account.AccountId, other, UserId "alice")
                Expect.equal refused (Ok(Error account)) "answers the account as it stands"
                let! stored = store.Get("team-a", account.AccountId)
                Expect.equal stored (Ok account) "nothing was written"

                let! enabled = guarded.EnableIfDeclared("team-a", account.AccountId, reports, UserId "alice")

                let active = {
                    account with
                        Status = ServiceAccountStatus.Active
                }

                Expect.equal enabled (Ok(Ok active)) "declared as given"
                let! stored = store.Get("team-a", account.AccountId)
                Expect.equal stored (Ok active) "stored"
            }

            testCaseAsync $"a guarded write gives the store's other refusals unchanged, over {storageName}"
            <| async {
                let! _, guarded, account = withAccount ServiceAccountStatus.Disabled

                let! disabled = guarded.MintTokenIfDeclared(mintOn "team-a" account.AccountId, reports)
                Expect.equal disabled (Error ServiceAccountError.AccountDisabled) "a disabled account mints nothing"

                let! mint = guarded.MintTokenIfDeclared(mintOn "team-b" account.AccountId, reports)
                Expect.equal mint (Error ServiceAccountError.AccountNotFound) "no such account in another scope"

                let! enable = guarded.EnableIfDeclared("team-b", account.AccountId, reports, UserId "alice")
                Expect.equal enable (Error ServiceAccountError.AccountNotFound) "no such account in another scope"
            }

        testCaseAsync "a guarded enable is audited when it writes, and only then"
        <| async {
            let audit = TestAuditLog()
            let store = ServiceAccountStore.create (InMemoryBlobStorage()) audit Logger.silent
            let guarded = store :?> IGuardedServiceAccountStore
            let reports = Map.ofList [ "reports", [ ModulePermission.Read ] ]

            let! created =
                store.Create {
                    DisplayName = "ci"
                    ScopeId = "team-a"
                    Permissions = reports
                    CreatedBy = "alice"
                }

            let account = Expect.wantOk created "created"
            let! _ = guarded.EnableIfDeclared("team-a", account.AccountId, Map.empty, UserId "alice")
            let! _ = guarded.EnableIfDeclared("team-a", account.AccountId, reports, UserId "alice")
            // The rows are written in the background: the account's and the status's.
            Expect.isTrue (Recording.waitForCount 2 audit.Recording) "both rows are written"

            let statusRows =
                audit.Events
                |> List.choose (function
                    | AuditEvent.ServiceAccountStatusChanged payload -> Some payload
                    | _ -> None)

            Expect.equal
                statusRows
                [
                    {
                        UserId = UserId "alice"
                        AccountId = account.AccountId
                        Disabled = false
                    }
                ]
                "one row, for the enable that wrote"
        }
    ]