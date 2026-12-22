// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.FactStores.Tests.CompositionProfileBindingTests

open System.Reflection
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Support.CompositionProfileDocument

// The composition profile binds a setting to this companion's builder. The core
// pack holds the rest of the profile's surface; the target is resolved here,
// beside the assembly that ships it.

[<Literal>]
let private Companion = "ToolUp.FactStores.Postgres"

let tests =
    testList "Composition profile — the companion's bound builders" [
        test "every target the surface binding names in this assembly resolves to a builder returning the application" {
            let targets = targetsIn Companion (load ())
            Expect.isNonEmpty targets "the profile binds at least one builder here"
            Expect.isTrue (companionAssemblies.Contains Companion) "the core pack leaves this assembly to this pack"

            Expect.equal
                (targets |> List.collect (fun (path, e) -> resolveBoundTarget path e))
                []
                "every target resolves"

            for path, e in targets do
                let planted = "\"withPlantedBuilder\""
                let named = "\"" + (str "member" e |> Option.defaultValue "?") + "\""
                let broken = JsonDocument.Parse(e.GetRawText().Replace(named, planted)).RootElement

                Expect.isNonEmpty
                    (resolveBoundTarget path broken)
                    (path + ": a builder that is not there must be reported")

            for path, e in targets do
                match resolveType Companion (str "type" e |> Option.defaultValue "?") with
                | Error reason -> failtestf "%s: %s" path reason
                | Ok owner ->
                    Expect.isTrue
                        (owner.GetMethods(BindingFlags.Public ||| BindingFlags.Static)
                         |> Array.exists (fun m -> Some m.Name = str "member" e && m.ReturnType = typeof<ServerApp>))
                        (path + ": the member returns the application")
        }
    ]