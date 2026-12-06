module ToolUp.Platform.Config.ConfigHandler

open Microsoft.AspNetCore.Http
open ToolUp.Platform

/// Build the `IConfigApi` ToolUp.Remoting handler. Resolves
/// `IConfigStore`, `AccessContext`, and `ITeamStore` lazily from DI per
/// request (same pattern as `AISettingsHandler` and the built-in
/// `PlatformApi`). Registered modules come from `ServerConfig.ModuleConfigs`
/// and are captured at compose time — the list doesn't change within a
/// process lifetime.
///
/// Scope isolation and write gating:
/// - Read and write paths both resolve `AccessContext.configScope`;
///   `Anonymous` (no persistent config) short-circuits to an error.
/// - Writes additionally pass `WriteGate.require`, which states the verdict
///   for every subject kind (Owner/Admin in a team; a signed-in user owns
///   its personal scope; a service account needs `Write` declared on
///   `WriteGate.Surface.Configuration`; any other claim bearer is refused).
/// - Reads are ungated within the caller's resolved scope — a team
///   member can see team config, a user can see their own. Cross-scope
///   reads are impossible; the handler never resolves another scope.
let configApi (entries: ModuleConfigEntry list) (ctx: HttpContext) : IConfigApi =

    let store = ctx.RequestServices.GetService(typeof<IConfigStore>) :?> IConfigStore

    let logger: ILogger =
        match ctx.RequestServices.GetService(typeof<ILogger>) with
        | :? ILogger as l -> l
        | _ ->
            { new ILogger with
                member _.Debug _ = ()
                member _.Info _ = ()
                member _.Warn _ = ()
                member _.Error(_, _) = ()
            }

    let accessContext =
        AccessContext.tryResolve ctx.RequestServices
        |> Option.defaultWith (fun () -> AccessContext.unresolved "ConfigHandler")

    let scopeOpt = AccessContext.configScope accessContext

    let findEntry (moduleKey: string) =
        entries |> List.tryFind (fun e -> e.ModuleKey = moduleKey)

    let ensureWriteAllowed () : Async<Result<unit, string>> =
        WriteGate.requireDescribed
            (WriteGate.teamsOf ctx)
            WriteGate.Surface.Configuration
            "modify team configuration"
            accessContext

    let withScope (f: StorageScope -> Async<Result<_, string>>) = async {
        match scopeOpt with
        | None ->
            return Error "Configuration is not available in this mode. Sign in or join a team to configure modules."
        | Some scope -> return! f scope
    }

    let withWriteScope (f: StorageScope -> Async<Result<_, string>>) = async {
        let! rbac = ensureWriteAllowed ()

        match rbac with
        | Error msg -> return Error msg
        | Ok() -> return! withScope f
    }

    {
        ListModules = fun () -> async { return entries }

        GetModuleConfig =
            fun moduleKey ->
                withScope (fun scope -> async {
                    match findEntry moduleKey with
                    | None -> return Error $"Unknown module config key: '{moduleKey}'."
                    | Some entry ->
                        let! values = store.GetRaw(scope, moduleKey)

                        return
                            Ok {
                                ModuleKey = moduleKey
                                Schema = entry.Schema
                                Values = values
                            }
                })

        GetAllModuleConfigs =
            fun () -> async {
                // Boot-path batch: one round-trip for every module's
                // persisted map instead of the client's ListModules +
                // per-module GetModuleConfig fan-out. No config scope
                // (Anonymous) yields an empty map — the same empty-config
                // result the per-module path produced, never an error.
                // The per-key reads run in parallel; on a remote
                // IConfigStore (one blob per scope/module) that keeps the
                // server-side cost a single fan-out, not a serial walk.
                match scopeOpt with
                | None -> return Map.empty
                | Some scope ->
                    let! pairs =
                        entries
                        |> List.map (fun entry -> async {
                            let! values = store.GetRaw(scope, entry.ModuleKey)
                            return entry.ModuleKey, values
                        })
                        |> Async.Parallel

                    return Map.ofArray pairs
            }

        SaveModuleConfig =
            fun (moduleKey, values) ->
                withWriteScope (fun scope -> async {
                    match findEntry moduleKey with
                    | None -> return Error $"Unknown module config key: '{moduleKey}'."
                    | Some entry ->
                        let! result = store.SetRaw(scope, moduleKey, values, entry.Schema)

                        match result with
                        | Ok() ->
                            logger.Info
                                $"Config: saved moduleKey='{moduleKey}' scope={scope.Container} fields={values.Count}"

                            return Ok()
                        | Error e ->
                            logger.Warn $"Config: save failed moduleKey='{moduleKey}' scope={scope.Container}: {e}"

                            return Error e
                })

        ClearModuleConfig =
            fun moduleKey ->
                withWriteScope (fun scope -> async {
                    match findEntry moduleKey with
                    | None -> return Error $"Unknown module config key: '{moduleKey}'."
                    | Some _ ->
                        do! store.Clear(scope, moduleKey)

                        logger.Info $"Config: cleared moduleKey='{moduleKey}' scope={scope.Container}"

                        return Ok()
                })
    }