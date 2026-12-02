module ToolUp.Platform.Tests.InProcess.FileSecretStoreTests

open Expecto
open ToolUp.Platform.Secrets
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Config
open ToolUp.Platform.Testing

/// Bind the `ISecretStore` contract test pack to `FileSecretStore`.
/// Each factory call creates a unique temp directory and constructs a
/// store targeting it — the optional `baseDir` ctor param lets tests
/// avoid cwd manipulation and run in parallel without collisions. The
/// path-override pack builds the store over an explicit file path instead.
let tests =
    let factory () =
        let dir = TempDir.forRun "secret-test"
        FileSecretStore.FileSecretStore(baseDir = dir.Path) :> ISecretStore

    let freshPath () =
        (TempDir.forRun "secret-override").File "secrets.json"

    let factoryAt (path: string) =
        FileSecretStore.FileSecretStore(path = path) :> ISecretStore

    testList "FileSecretStore" [
        ISecretStoreContract.tests "FileSecretStore" factory
        ISecretStoreContract.pathOverrideTests "FileSecretStore" freshPath factoryAt
    ]