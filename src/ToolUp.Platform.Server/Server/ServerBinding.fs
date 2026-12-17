// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Where a forge server's HTTP listener binds, which setting
/// decided it, and the preflight that refuses a deployed server left on the
/// loopback default.
///
/// Until 0.26.0 the host builder hard-coded `UseUrls("http://0.0.0.0:<port>")`:
/// every forge server, local runs and test runs included, listened on every
/// interface, and `ASPNETCORE_URLS` had no effect because a URL set in code
/// overrides it. The listen address is now configuration, resolved in this
/// precedence (first match wins):
///
///   1. `Kestrel:Endpoints:*` configuration (`Kestrel__Endpoints__<name>__Url`)
///      — ASP.NET Core binds those and ignores every URL setting below;
///   2. the `urls` host setting — `ASPNETCORE_URLS`, `DOTNET_URLS`, an `urls`
///      key in `appsettings.json`, or a launch profile's `applicationUrl`;
///   3. `SERVER_BIND_ADDRESS`, then `ServerConfig.BindAddress`, on
///      `SERVER_PORT` / `ServerConfig.Port`;
///   4. nothing configured: loopback `127.0.0.1` on that port.
///
/// Forge calls `UseUrls` only for rungs 3 and 4, so rungs 1 and 2 behave
/// exactly as ASP.NET Core documents them.
module ToolUp.Platform.Config.ServerBinding

open ToolUp.Platform

open System
open System.Net
open Microsoft.Extensions.Configuration

/// The address an unconfigured forge server listens on.
[<Literal>]
let DefaultBindAddress = "127.0.0.1"

/// The environment variable that overrides `ServerConfig.BindAddress`. Like
/// `SERVER_PORT` it carries no `TOOLUP_` prefix: orchestrators and launchers
/// inject the pair together.
[<Literal>]
let BindAddressEnvVar = ConfigKeys.Names.serverBindAddress

/// Which setting decided where the HTTP listener binds, in precedence order.
type ListenSource =
    /// `Kestrel:Endpoints:*` configuration. ASP.NET Core binds these
    /// endpoints and ignores the `urls` setting and forge's address.
    | KestrelEndpoints
    /// The `urls` host setting (`ASPNETCORE_URLS`, `DOTNET_URLS`, an `urls`
    /// configuration key, a launch profile's `applicationUrl`).
    | HostUrls
    /// `SERVER_BIND_ADDRESS`, else `ServerConfig.BindAddress`.
    | ConfiguredBindAddress
    /// Nothing configured: the loopback default.
    | DefaultLoopback

/// The listener's resolved binding: the deciding setting and the URLs it
/// names. Forge applies `Urls` with `UseUrls` only when `Source` is
/// `ConfiguredBindAddress` or `DefaultLoopback`.
type ListenPlan = {
    Source: ListenSource
    Urls: string list
}

/// Validate a bind address: an IPv4 / IPv6 literal (IPv6 with or without
/// brackets) or `localhost`. Returns the canonical form, or the reason it
/// was refused. A bare integer (`"1"`, which `IPAddress.TryParse` would read
/// as `0.0.0.1`) and a hostname are refused, because neither is what an
/// operator writing a bind address means.
let parseBindAddress (raw: string) : Result<string, string> =
    let trimmed = if isNull raw then "" else raw.Trim()

    let unbracketed =
        if trimmed.StartsWith "[" && trimmed.EndsWith "]" then
            trimmed.Substring(1, trimmed.Length - 2)
        else
            trimmed

    if String.Equals(unbracketed, "localhost", StringComparison.OrdinalIgnoreCase) then
        Ok "localhost"
    else
        let looksLikeLiteral = unbracketed.Contains ':' || unbracketed.Split('.').Length = 4

        match IPAddress.TryParse unbracketed with
        | true, ip when looksLikeLiteral -> Ok(ip.ToString())
        | _ ->
            Error(
                sprintf
                    "%s=%s is not a bind address. Expected an IPv4 or IPv6 literal or `localhost`: 127.0.0.1 (loopback, the default), 0.0.0.0 (all IPv4 interfaces) or :: (all interfaces)."
                    BindAddressEnvVar
                    trimmed
            )

/// The bind address in force: `SERVER_BIND_ADDRESS` when set (non-empty),
/// else `ServerConfig.BindAddress`; `None` means the loopback default.
/// Fails loud on an address `parseBindAddress` refuses, naming it.
let configuredBindAddress (config: ServerConfig) (envValue: string option) : string option =
    let raw =
        match envValue with
        | Some v when not (String.IsNullOrWhiteSpace v) -> Some v
        | _ -> config.BindAddress

    raw
    |> Option.map (fun r ->
        match parseBindAddress r with
        | Ok address -> address
        | Error reason -> failwith reason)

/// `http://<address>:<port>`, bracketing an IPv6 literal.
let private forgeUrl (address: string) (port: string) =
    if address.Contains ':' then
        sprintf "http://[%s]:%s" address port
    else
        sprintf "http://%s:%s" address port

let private splitUrls (urls: string) =
    urls.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> List.ofArray

/// Resolve the listen plan from the host configuration (the
/// `WebApplicationBuilder`'s, which carries `ASPNETCORE_*` variables, the
/// `urls` key and the `Kestrel` section), the configured bind address
/// (`configuredBindAddress`) and the port.
let resolve (configuration: IConfiguration) (bindAddress: string option) (serverPort: string) : ListenPlan =
    let endpointUrls =
        configuration.GetSection("Kestrel:Endpoints").GetChildren()
        |> Seq.map (fun endpoint -> endpoint["Url"])
        |> Seq.filter (String.IsNullOrWhiteSpace >> not)
        |> List.ofSeq

    let hostUrls =
        match configuration["urls"] with
        | null -> []
        | urls -> splitUrls urls

    if not endpointUrls.IsEmpty then
        {
            Source = KestrelEndpoints
            Urls = endpointUrls
        }
    elif not hostUrls.IsEmpty then
        { Source = HostUrls; Urls = hostUrls }
    else
        match bindAddress with
        | Some address -> {
            Source = ConfiguredBindAddress
            Urls = [ forgeUrl address serverPort ]
          }
        | None -> {
            Source = DefaultLoopback
            Urls = [ forgeUrl DefaultBindAddress serverPort ]
          }

/// True when a listen URL's host is loopback (`localhost`, `127.x`, `::1`).
/// The wildcard hosts (`+`, `*`), the any-addresses (`0.0.0.0`, `::`) and a
/// hostname (which Kestrel binds on every interface) are not.
let isLoopbackUrl (url: string) : bool =
    let afterScheme =
        match url.IndexOf "://" with
        | -1 -> url
        | i -> url.Substring(i + 3)

    let authority =
        match afterScheme.IndexOf '/' with
        | -1 -> afterScheme
        | i -> afterScheme.Substring(0, i)

    let host =
        if authority.StartsWith "[" then
            match authority.IndexOf ']' with
            | -1 -> authority
            | i -> authority.Substring(1, i - 1)
        else
            match authority.LastIndexOf ':' with
            | -1 -> authority
            | i -> authority.Substring(0, i)

    if String.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) then
        true
    else
        match IPAddress.TryParse host with
        | true, ip -> IPAddress.IsLoopback ip
        | _ -> false

/// The signals by which forge recognises a deployed posture, each rendered
/// as the sentence the preflight quotes. Empty for a local run.
///
///   * `DOTNET_RUNNING_IN_CONTAINER=true` — set by the official .NET container
///     images, which the shipped Dockerfile templates build on;
///   * `KUBERNETES_SERVICE_HOST` set — present in every Kubernetes pod;
///   * `ServerConfig.MultiInstance.ReplicaCount > 1` — instances behind a load balancer,
///     which cannot reach a loopback listener on another host.
let deployedSignals (config: ServerConfig) (getEnv: string -> string option) : string list = [
    match getEnv "DOTNET_RUNNING_IN_CONTAINER" with
    | Some v when String.Equals(v.Trim(), "true", StringComparison.OrdinalIgnoreCase) ->
        "DOTNET_RUNNING_IN_CONTAINER=true (the process runs in a container)"
    | _ -> ()

    match getEnv "KUBERNETES_SERVICE_HOST" with
    | Some v when not (String.IsNullOrWhiteSpace v) ->
        "KUBERNETES_SERVICE_HOST is set (the process runs in a Kubernetes pod)"
    | _ -> ()

    if config.MultiInstance.ReplicaCount > 1 then
        sprintf
            "ServerConfig.MultiInstance.ReplicaCount = %d (instances behind a load balancer)"
            config.MultiInstance.ReplicaCount
]

/// Read an environment variable, folding null / empty to `None`.
let envValue (name: string) : string option =
    match Environment.GetEnvironmentVariable name with
    | null
    | "" -> None
    | v -> Some v

/// Why a run is not a local loopback run, read through `getEnv` for the
/// deployed signals and `getSetting` for `SERVER_BIND_ADDRESS`: the deployed
/// posture the listener's preflight recognises (a container, a Kubernetes
/// pod, more than one replica), a listener bound off loopback, or a public
/// base URL. Empty for a local loopback run.
let internal notLocalLoopbackWith
    (getEnv: string -> string option)
    (getSetting: string -> string option)
    (config: ServerConfig)
    : string list =
    [
        yield! deployedSignals config getEnv

        let bound =
            getSetting ConfigKeys.Names.serverBindAddress
            |> Option.filter (String.IsNullOrWhiteSpace >> not)
            |> Option.orElse config.BindAddress
            |> Option.map (fun raw ->
                match parseBindAddress raw with
                | Ok address -> address
                | Error _ -> raw.Trim())

        let loopback (address: string) =
            match IPAddress.TryParse address with
            | true, ip -> IPAddress.IsLoopback ip
            | _ -> address = "localhost"

        match bound with
        | Some address when not (loopback address) ->
            sprintf "the listener binds %s, off loopback (SERVER_BIND_ADDRESS / ServerConfig.BindAddress)" address
        | _ -> ()

        match config.PublicBaseUrl with
        | Some url when not (String.IsNullOrWhiteSpace url) ->
            sprintf "ServerConfig.PublicBaseUrl = %s (a public surface)" url
        | _ -> ()
    ]

/// Why this run is not a local loopback run, each reason the
/// sentence a start-up check quotes; empty for a local loopback run. The one
/// line every check that relaxes something for a developer's machine draws:
/// the grounding-certificate signer guard and the unsealed-start check.
let notLocalLoopback (config: ServerConfig) : string list =
    notLocalLoopbackWith envValue ConfigResolution.tryValue config

/// Whether a value of `TOOLUP_ACCEPT_UNSEALED_START` reads on, in the
/// spellings every registry boolean accepts.
let internal unsealedStartAccepted (raw: string option) : bool =
    raw
    |> Option.exists (fun raw -> ConfigKeys.trueTokens.Contains(raw.Trim().ToLowerInvariant()))

/// Whether `TOOLUP_ACCEPT_UNSEALED_START`, as configured, is on.
let internal unsealedStartSet () : bool =
    unsealedStartAccepted (ConfigResolution.tryValue ConfigKeys.Names.acceptUnsealedStart)

/// Whether a run given no sealed deploy record may start unsealed, from
/// whether the setting is on and why the run is not a local loopback run:
/// `Ok` only for both, and otherwise the reason, naming the setting.
let internal unsealedStart (accepted: bool) (notLocal: string list) : Result<unit, string> =
    let setting = ConfigKeys.Names.acceptUnsealedStart

    match accepted, notLocal with
    | true, [] -> Ok()
    | false, _ ->
        Error(
            sprintf
                "No sealed deploy record was supplied, and this host declares a signed start. A local loopback run may start unsealed with %s=true; any other run is started from its sealed deploy record."
                setting
        )
    | true, reasons ->
        Error(
            sprintf
                "%s is true, but this is not a local loopback run: %s. The setting lets a developer's machine start with no sealed deploy record and nothing else. Unset it, and start this host from its sealed deploy record."
                setting
                (String.concat "; " reasons)
        )

/// Why the listener's addresses are not a local loopback run's, one reason
/// per listen URL off loopback (`isLoopbackUrl`), each naming the setting
/// that decided it. The `urls` host setting and `Kestrel:Endpoints` are
/// read here, where the plan resolved them; an address decided by
/// `SERVER_BIND_ADDRESS` / `ServerConfig.BindAddress` is `notLocalLoopback`'s
/// reason already and is not quoted twice. A plan naming no URL cannot show
/// that the host listens on loopback only, so it is a reason too. A process
/// with no listener (`None`, a worker) has no address to judge, and the
/// deployed signals alone decide.
let internal listenReasons (plan: ListenPlan option) : string list = [
    match plan with
    | None -> ()
    | Some p when p.Urls.IsEmpty -> "the listener names no address, so it is not shown to listen on loopback only"
    | Some p ->
        let setting =
            match p.Source with
            | KestrelEndpoints -> Some "the Kestrel:Endpoints configuration"
            | HostUrls -> Some "the urls host setting (ASPNETCORE_URLS / DOTNET_URLS / urls / applicationUrl)"
            | ConfiguredBindAddress
            | DefaultLoopback -> None

        match setting with
        | None -> ()
        | Some setting ->
            for url in p.Urls do
                if not (isLoopbackUrl url) then
                    sprintf "the listener binds %s, off loopback, as %s states" url setting
]

/// The unsealed-start check. `TOOLUP_ACCEPT_UNSEALED_START` true outside a
/// local loopback run refuses the start with an `Error`, never a warning,
/// whether or not the composition declares a signed start: an
/// acknowledgement that a developer's machine may start unsealed is a
/// mistake anywhere else. The run is judged on the deployed signals and a
/// public base URL (`posture`) and on every address the listener binds
/// (`plan`, `listenReasons`). `Ok` when the setting is off, or on in a local
/// loopback run. `accepted` and `posture` are read when the check runs.
type internal UnsealedStartValidator(plan: ListenPlan option, accepted: unit -> bool, posture: unit -> string list) =

    interface ConfigValidation.IConfigValidator with
        member _.Name = "unsealed-start"
        member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

        member _.Validate() = async {
            if not (accepted ()) then
                return ConfigValidation.ValidationResult.Ok
            else
                match unsealedStart true (posture () @ listenReasons plan) with
                | Ok() -> return ConfigValidation.ValidationResult.Ok
                | Error reason -> return ConfigValidation.ValidationResult.Error reason
        }

/// The bind-address preflight. A server whose every listen URL is loopback, in a
/// posture forge recognises as deployed, cannot be reached by anything
/// outside its own host or network namespace:
///
///   * on the DEFAULT loopback (nothing configured) it is an `Error` naming
///     the signal and `SERVER_BIND_ADDRESS=0.0.0.0` — the 0.26.0 default
///     changed under the deployment, and a server that cannot be reached
///     must not start looking healthy;
///   * on an EXPLICITLY configured loopback it is a `Warning` — the operator
///     stated it, and a sidecar proxy sharing the pod's network namespace
///     reaching the server over loopback is a legitimate topology.
///
/// `Ok` for a local run, a `WorkerOnly` process (no listener: pass
/// `plan = None`), or any listen URL that is not loopback.
type ServerBindsConfiguredAddressValidator(plan: ListenPlan option, signals: string list, ?timeout: TimeSpan) =
    let timeout = defaultArg timeout ConfigValidation.IConfigValidator.defaultTimeout

    interface ConfigValidation.IConfigValidator with
        member _.Name = "server-bind-address"
        member _.Timeout = timeout

        member _.Validate() = async {
            match plan with
            | None -> return ConfigValidation.ValidationResult.Ok
            | Some _ when signals.IsEmpty -> return ConfigValidation.ValidationResult.Ok
            | Some p when p.Urls.IsEmpty || not (p.Urls |> List.forall isLoopbackUrl) ->
                return ConfigValidation.ValidationResult.Ok
            | Some p ->
                let urls = String.concat ", " p.Urls
                let why = String.concat "; " signals

                match p.Source with
                | DefaultLoopback ->
                    return
                        ConfigValidation.ValidationResult.Error(
                            sprintf
                                "This server listens only on loopback (%s), the default since 0.26.0, but it runs in a deployed posture: %s. Nothing outside this host or container can reach it. Set SERVER_BIND_ADDRESS=0.0.0.0 (or ServerConfig.BindAddress = Some \"0.0.0.0\"; \"::\" for all interfaces) to listen on every interface. See docs/migrations/1000-server-bind-address.md."
                                urls
                                why
                        )
                | ConfiguredBindAddress
                | HostUrls
                | KestrelEndpoints ->
                    let setting =
                        match p.Source with
                        | KestrelEndpoints -> "the Kestrel:Endpoints configuration"
                        | HostUrls -> "the urls host setting (ASPNETCORE_URLS / DOTNET_URLS / applicationUrl)"
                        | _ -> "SERVER_BIND_ADDRESS / ServerConfig.BindAddress"

                    return
                        ConfigValidation.ValidationResult.Warning(
                            sprintf
                                "This server listens only on loopback (%s), as %s states, in a deployed posture: %s. Only a caller sharing its network namespace (a sidecar proxy in the same pod) can reach it. If that is not the topology, change %s to a non-loopback address (SERVER_BIND_ADDRESS=0.0.0.0)."
                                urls
                                setting
                                why
                                setting
                        )
        }