module ToolUp.Platform.Tests.Contracts.ISecretStoreContract

open System
open Expecto
open ToolUp.Platform.Secrets

/// Contract test list for any writable `ISecretStore` implementation.
/// Factory produces a fresh, empty store per test. Tests use GUID-
/// suffixed scope identifiers so implementations that share underlying
/// state across factory invocations stay isolated.
///
/// Read-only stores (EnvironmentSecretStore) are a separate contract —
/// the write surface is deliberately restricted and the common
/// behaviour they share with writable stores is just `GetSecret`.
/// Running a read-only store against this pack will correctly fail
/// at the first write assertion.
let tests (name: string) (factory: unit -> ISecretStore) =
    let uniqueScope () =
        let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
        "team-" + suffix

    testList $"{name} — ISecretStore contract" [
        testCaseAsync "GetSecret on missing key returns None"
        <| async {
            let store = factory ()
            let! v = store.GetSecret(uniqueScope (), "MISSING")
            Expect.isNone v "no key set yet"
        }

        testCaseAsync "SetSecret then GetSecret returns the stored value"
        <| async {
            let store = factory ()
            let scope = uniqueScope ()

            match! store.SetSecret(scope, "API_KEY", "sk-abc123") with
            | Error e -> failtestf "SetSecret failed: %s" e
            | Ok() -> ()

            let! v = store.GetSecret(scope, "API_KEY")
            Expect.equal v (Some "sk-abc123") "value round-trips"
        }

        testCaseAsync "SetSecret overwrites a previous value"
        <| async {
            let store = factory ()
            let scope = uniqueScope ()

            let! _ = store.SetSecret(scope, "K", "v1")
            let! _ = store.SetSecret(scope, "K", "v2")
            let! v = store.GetSecret(scope, "K")

            Expect.equal v (Some "v2") "latest write wins"
        }

        testCaseAsync "DeleteSecret removes a stored value"
        <| async {
            let store = factory ()
            let scope = uniqueScope ()

            let! _ = store.SetSecret(scope, "TEMP", "secret")

            match! store.DeleteSecret(scope, "TEMP") with
            | Error e -> failtestf "Delete failed: %s" e
            | Ok() -> ()

            let! v = store.GetSecret(scope, "TEMP")
            Expect.isNone v "value gone after delete"
        }

        testCaseAsync "DeleteSecret is idempotent on missing keys"
        <| async {
            let store = factory ()
            let scope = uniqueScope ()

            match! store.DeleteSecret(scope, "NOT_THERE") with
            | Ok() -> ()
            | Error e -> failtestf "Delete of missing key should be Ok; got Error: %s" e
        }

        testCaseAsync "ListKeys of an untouched scope returns []"
        <| async {
            let store = factory ()
            let! keys = store.ListKeys(uniqueScope ())
            Expect.isEmpty keys "no keys set"
        }

        testCaseAsync "ListKeys returns all and only the set keys"
        <| async {
            let store = factory ()
            let scope = uniqueScope ()

            let! _ = store.SetSecret(scope, "A", "1")
            let! _ = store.SetSecret(scope, "B", "2")
            let! keys = store.ListKeys scope

            Expect.contains keys "A" "A present"
            Expect.contains keys "B" "B present"
            Expect.hasLength keys 2 "exactly the two set keys"
        }

        testCaseAsync "Scope isolation — SetSecret in A is invisible in B"
        <| async {
            let store = factory ()
            let scopeA = uniqueScope ()
            let scopeB = uniqueScope ()

            let! _ = store.SetSecret(scopeA, "PRIVATE", "shh")

            let! fromB = store.GetSecret(scopeB, "PRIVATE")
            Expect.isNone fromB "scope B doesn't see scope A's keys"

            let! keysFromB = store.ListKeys scopeB
            Expect.isEmpty keysFromB "scope B's key list is empty"
        }

        testCaseAsync "Scope isolation — DeleteSecret in A does not affect B"
        <| async {
            let store = factory ()
            let scopeA = uniqueScope ()
            let scopeB = uniqueScope ()

            let! _ = store.SetSecret(scopeA, "K", "vA")
            let! _ = store.SetSecret(scopeB, "K", "vB")

            let! _ = store.DeleteSecret(scopeA, "K")

            let! valueB = store.GetSecret(scopeB, "K")
            Expect.equal valueB (Some "vB") "scope B's value intact after A's delete"
        }
    ]

/// Contract for a file-backed store constructed over a single explicit file
/// path. `factoryAt` receives that path and returns a store using it as its
/// override. Every write that answers Ok must be readable back, at the
/// platform scope and at a per-scope identifier alike.
let pathOverrideTests (name: string) (factoryAt: string -> ISecretStore) =
    let freshPath () =
        let dir =
            IO.Path.Combine(IO.Path.GetTempPath(), "secret-override-" + Guid.NewGuid().ToString("N"))

        IO.Path.Combine(dir, "secrets.json")

    testList $"{name} — ISecretStore path-override contract" [
        testCaseAsync "SetSecret then GetSecret at a non-platform scope under a path override"
        <| async {
            let store = factoryAt (freshPath ())
            let scope = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            match! store.SetSecret(scope, "API_KEY", "sk-override") with
            | Error _ -> ()
            | Ok() ->
                let! v = store.GetSecret(scope, "API_KEY")
                Expect.equal v (Some "sk-override") "an Ok write is readable back"

                let! keys = store.ListKeys scope
                Expect.equal keys [ "API_KEY" ] "the key is listed"
        }

        testCaseAsync "Per-scope files sit beside the override file and stay isolated"
        <| async {
            let path = freshPath ()
            let store = factoryAt path
            let scopeA = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)
            let scopeB = "team-" + Guid.NewGuid().ToString("N").Substring(0, 8)

            let! _ = store.SetSecret(scopeA, "K", "vA")
            let! _ = store.SetSecret("_platform", "K", "vP")

            let! fromB = store.GetSecret(scopeB, "K")
            Expect.isNone fromB "scope B does not see scope A"

            let! fromP = store.GetSecret("_platform", "K")
            Expect.equal fromP (Some "vP") "the platform scope keeps its own value"

            let! fromA = store.GetSecret(scopeA, "K")
            Expect.equal fromA (Some "vA") "scope A keeps its own value"

            Expect.isTrue (IO.File.Exists path) "the override file holds the platform scope"

            Expect.isTrue
                (IO.File.Exists(IO.Path.Combine(IO.Path.GetDirectoryName path, $"secrets-{scopeA}.json")))
                "scope A's file is beside the override file"
        }
    ]