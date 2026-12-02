module ToolUp.Platform.Config.ConfigPlaceholderValidator

open System
open ToolUp.Platform
open ToolUp.Platform.ConfigValidation

// ─── A setting still holding a placeholder refuses the boot, by name ─
//
// Two kinds of value reach a process looking like configuration while being
// nothing of the sort. A provisioning script writes a placeholder into a
// setting it cannot fill yet (`pending-operator:` …) for an operator to
// replace; and a hosting platform that cannot resolve a reference hands the
// process the reference text itself — App Service passes a Key Vault or App
// Configuration reference it failed to resolve through verbatim, as the
// literal `@Microsoft.KeyVault(...)` / `@Microsoft.AppConfiguration(...)`.
// Either way every presence check passes (the value is non-empty) and the
// deployment fails later and somewhere else, with nothing naming the setting.
// A check outside the process cannot see this: it can read the vault, never
// what the process received.
//
// **Prefix, not substring.** A marker refuses a value that BEGINS with it
// (after trimming, case-insensitively). A placeholder or an unresolved
// reference is the whole value; an ordinary value that merely mentions the
// word is not one, and must never refuse a boot.
//
// **Only the keys the registry knows.** The registry is the set the platform
// reads; an unregistered variable is the unknown-key guard's concern, and
// inspecting the whole environment would refuse a boot over a setting nothing
// reads.
//
// **The value is never written down.** The refusal names the key, the layer
// it came from and the marker it begins with. A placeholder's value is often a
// vault address or a secret's name, and the startup log is not where either
// belongs — whether or not the key is marked secret.
//
// The deployment extends the marker set through
// `TOOLUP_CONFIG_PLACEHOLDER_MARKERS`; it can add markers, never remove the
// built-in ones.

/// The markers every deployment refuses: the provisioning placeholder
/// convention, and the two reference forms App Service passes through
/// verbatim when it cannot resolve them.
let builtInMarkers: string list = [ "pending-operator:"; "@Microsoft.KeyVault("; "@Microsoft.AppConfiguration(" ]

/// The built-in markers followed by the deployment's additions: the
/// comma-separated entries of `added`, trimmed, empty entries dropped.
let markers (added: string option) : string list =
    let additions =
        match added with
        | None -> []
        | Some raw ->
            raw.Split(',')
            |> Array.map _.Trim()
            |> Array.filter (fun m -> m <> "")
            |> List.ofArray

    builtInMarkers @ additions

/// The first marker `value` begins with (after trimming, case-insensitively),
/// or `None` for an ordinary value.
let markerOf (markers: string list) (value: string) : string option =
    let trimmed = value.Trim()

    markers
    |> List.tryFind (fun m -> trimmed.StartsWith(m, StringComparison.OrdinalIgnoreCase))

/// Refuses startup when a registered key's resolved value begins with a
/// placeholder marker, naming every such key and never its value. Reads
/// through the config-resolution seam, so it covers the environment, the
/// manifest and the selected profile alike.
type ConfigPlaceholderValidator(?timeout: TimeSpan) =
    let timeout = defaultArg timeout IConfigValidator.defaultTimeout

    interface IConfigValidator with
        member _.Name = "config-placeholders"
        member _.Timeout = timeout

        member _.Validate() = async {
            let markers =
                markers (ConfigResolution.tryValue ConfigKeys.Names.configPlaceholderMarkers)

            let problems =
                ConfigKeys.all
                // A build / test / analyzer key is not read by a running
                // server, so a leftover value must not refuse its boot. The
                // markers key holds the markers themselves.
                |> List.filter (fun k ->
                    not (ConfigKeys.isToolingKey k.EnvVar)
                    && k.EnvVar <> ConfigKeys.Names.configPlaceholderMarkers)
                |> List.choose (fun k ->
                    ConfigResolution.tryResolve k.EnvVar
                    |> Option.bind (fun (raw, source) ->
                        markerOf markers raw
                        |> Option.map (fun marker ->
                            sprintf
                                "%s (from %s) begins with %s"
                                k.EnvVar
                                (ConfigResolution.ConfigSource.label source)
                                marker)))

            match problems with
            | [] -> return Ok
            | _ ->
                return
                    Error(
                        sprintf
                            "Settings still holding a provisioning placeholder or an unresolved reference: %s. Each was provisioned but never given its real value, or names a reference the host could not resolve (a Key Vault reference the platform could not read reaches the process as its own text). Set the real value, or fix the reference and restart; the values are deliberately not shown."
                            (String.concat "; " problems)
                    )
        }