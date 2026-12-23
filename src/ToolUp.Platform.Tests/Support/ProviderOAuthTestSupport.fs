module ToolUp.Platform.Tests.Support.ProviderOAuthTestSupport

open System.Collections.Concurrent
open ToolUp.Platform
open ToolUp.Platform.Providers
open ToolUp.Platform.Infra

// ─── Phase 43.B/43.C — fixtures for the provider-OAuth substrate ───
//
// Kept out of `Contracts/IProviderOAuthFlowContract.fs` on purpose:
// that pack is copy-adoptable by an external implementer, so it
// carries its own fakes rather than importing them. These are for
// forge's own tests.

/// In-memory `IProviderProfile`, one profile per scope container.
let memoryProviderProfile () : IProviderProfile =
    let profiles = ConcurrentDictionary<string, ProviderProfile>()

    { new IProviderProfile with
        member _.Get scope = async {
            match profiles.TryGetValue scope.Container with
            | true, p -> return Some p
            | _ -> return None
        }

        member _.Set(scope, profile) = async {
            profiles[scope.Container] <- profile
            return Ok()
        }

        member _.Clear scope = async { profiles.TryRemove scope.Container |> ignore }

        member _.ResolveEntry(scope, surface, context) = async {
            match profiles.TryGetValue scope.Container with
            | true, p -> return ProviderProfile.resolveEntry surface context p
            | _ -> return None
        }

        member _.SetEntryHealth(scope, label, health) = async {
            match profiles.TryGetValue scope.Container with
            | true, p ->
                profiles[scope.Container] <- {
                    p with
                        Entries =
                            p.Entries
                            |> List.map (fun e -> if e.Label = label then { e with Health = health } else e)
                }

                return Ok()
            | _ -> return Ok()
        }
    }

/// A made-up vendor for `ProviderOAuthFlow.create`, so the substrate's own
/// connect, refresh and audit cases need no shipped provider.
let vendor: ProviderOAuthFlow.ProviderOAuthFlowConfig = {
    FlowName = "vendor-oauth"
    DisplayName = "Vendor"
    ProviderId = "vendor"
    DefaultEntryLabel = "Vendor"
    DefaultModel = None
    AuthorizeEndpoint = "https://vendor.example.test/oauth/authorize"
    TokenEndpoint = "https://vendor.example.test/oauth/token"
    RevokeEndpoint = Some "https://vendor.example.test/oauth/revoke"
    Scopes = [ "inference" ]
    HelpUrl = None
    SupportsPkce = true
}