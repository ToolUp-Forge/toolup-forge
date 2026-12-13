// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Compose.StartupModes

open System
open System.IO
open System.Text
open System.Text.Json
open ToolUp.Platform
open ToolUp.Platform.ConfigKeys
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.Compose.ConfigValidatorAggregator
open ToolUp.Platform.Config

// ─── Opt-in config-introspection startup modes ───────────────────────
//
// Two CLI flags let an operator introspect a deployment's resolved config
// without booting the HTTP server:
//
//   --print-config     resolve every config key and print its effective
//                      value (env value or declared default), secrets
//                      redacted. Answers "why didn't my flag take effect?"
//                      Runs BEFORE preflight so it prints even when the
//                      config would fail validation.
//
//   --validate-config  run the ConfigValidatorAggregator preflight over
//                      every registered IConfigValidator (the
//                      ComposeConfigValidators first-party set + every
//                      companion validator) and exit 0/non-zero with the
//                      outcome summary, without binding Kestrel.
//
// `--json` beside either prints the same answer as one JSON document
// instead of the text report, for a tool to read; the text form is
// unchanged. Neither form prints a secret's value.
//
// Both are opt-in: when neither flag is present `current ()` is
// `NormalBoot` and the boot path is byte-for-byte unchanged (GP 13). The
// modes are wired at the tail of `SDK.Server.compose`, where the resolved
// `ServerConfig` + the fully-registered validator `IServiceCollection`
// are both in hand.

/// The startup mode selected by a CLI flag. `NormalBoot` is the default
/// and the only mode that binds a listener; every other mode runs an
/// introspection task and terminates the process without serving.
type StartupMode =
    | NormalBoot
    | PrintConfig
    | ValidateConfig
    /// Run the deployment verification report and exit with its exit
    /// code, without binding a listener. The CI-invokable form of the
    /// Platform-Admin read: one command, a rendered report on stdout,
    /// non-zero only when a COMPOSED section failed or would not answer.
    | VerifyDeployment
    /// Emit the deployment's self-description (the composition
    /// inspector's panels, the verification report, the per-component seam
    /// reach) as JSON and exit, without binding a listener. The offline
    /// door `toolup describe --json` drives; the same documents the
    /// reflection tools serve a running deployment.
    | Describe
    /// Run one operator task a companion contributed (an `OperatorTask`
    /// registration, chosen by `--operator-task <name>`) against the composed
    /// services, and exit with its exit code, without binding a listener.
    /// The door `toolup facts migrate` drives. The task runs inside the
    /// deployment's own composition, so it reads the storage, the secrets
    /// and the stores the deployment composed rather than a second
    /// configuration of them.
    | RunOperatorTask
    /// Ask the running host, at the address this host's own settings bind,
    /// whether it is ready (its readiness endpoint), and exit with the
    /// answer: `HealthyExitCode`, `UnhealthyExitCode`, or
    /// `UnreachableExitCode` when no host answers. Binds no listener.
    | Health

/// Declared beside the configuration's install (`ConfigResolver`), which
/// reads it to withhold a setting outside its rule from a check.
[<Literal>]
let PrintConfigFlag = ConfigResolver.PrintConfigFlag

/// Declared beside the configuration's install, as `PrintConfigFlag` is.
[<Literal>]
let ValidateConfigFlag = ConfigResolver.ValidateConfigFlag

[<Literal>]
let VerifyDeploymentFlag = "--verify-deployment"

/// Declared beside the configuration's install, which reads it to route a
/// document check's logging to the error stream.
[<Literal>]
let DescribeFlag = ConfigResolver.DescribeFlag

/// Modifier for `--describe`: which document to emit
/// (`composition`, `verification-report`, `module-reach`). Repeatable;
/// absent means all three.
[<Literal>]
let DescribeSectionFlag = "--describe-section"

/// Modifier for `--describe`: which inspector panel the
/// `composition` document carries (`composition`, `surfaces`, `rules`,
/// `disclosure`, `provenance`). Absent means `composition`.
[<Literal>]
let DescribePanelFlag = "--describe-panel"

/// Modifier for `--describe`: write the JSON to this file rather than
/// stdout. Without it the document is the whole of stdout, the start-up
/// logging written to the error stream.
[<Literal>]
let DescribeOutFlag = ConfigResolver.DescribeOutFlag

/// `--health`: ask the running host whether it is ready (`Health`).
[<Literal>]
let HealthFlag = ConfigResolver.HealthFlag

/// `--operator-task <name> [task arguments…]`: run the named contributed
/// task. Every argument after the name is the task's own.
[<Literal>]
let OperatorTaskFlag = "--operator-task"

/// Modifier for `--operator-task`: write the task's report to this file
/// rather than stdout, for the reason `--describe-out` gives. It is read
/// from anywhere in argv and never handed to the task.
[<Literal>]
let OperatorTaskOutFlag = "--operator-task-out"

/// The values following every occurrence of `flag` in `argv`.
let private valuesOf (flag: string) (argv: string seq) : string list =
    argv
    |> Seq.pairwise
    |> Seq.choose (fun (a, b) ->
        if String.Equals(a, flag, StringComparison.OrdinalIgnoreCase) then
            Some b
        else
            None)
    |> List.ofSeq

/// The `--describe-section` values in this argv, in order.
let describeSections (argv: string seq) : string list = valuesOf DescribeSectionFlag argv

/// The `--describe-panel` value in this argv, if any (the last one wins).
let describePanel (argv: string seq) : string option =
    valuesOf DescribePanelFlag argv |> List.tryLast

/// The `--describe-out` value in this argv, if any (the last one wins).
let describeOut (argv: string seq) : string option =
    valuesOf DescribeOutFlag argv |> List.tryLast

/// The task `--operator-task` names, and the arguments that follow the
/// name (with any `--operator-task-out <file>` pair removed). `None` when
/// the flag is absent or carries no name.
let operatorTask (argv: string seq) : (string * string list) option =
    let rec dropOut (xs: string list) =
        match xs with
        | flag :: _ :: rest when String.Equals(flag, OperatorTaskOutFlag, StringComparison.OrdinalIgnoreCase) ->
            dropOut rest
        | x :: rest -> x :: dropOut rest
        | [] -> []

    let rec find (xs: string list) =
        match xs with
        | flag :: name :: rest when String.Equals(flag, OperatorTaskFlag, StringComparison.OrdinalIgnoreCase) ->
            Some(name, dropOut rest)
        | _ :: rest -> find rest
        | [] -> None

    find (List.ofSeq argv)

/// The `--operator-task-out` value in this argv, if any (the last one wins).
let operatorTaskOut (argv: string seq) : string option =
    valuesOf OperatorTaskOutFlag argv |> List.tryLast

/// One operator task a companion contributes to the `--operator-task`
/// startup mode: a name, a one-line summary (listed when an unknown name is
/// asked for), and the body. `Run` takes the built provider and the task's
/// own arguments and returns the report text with the process exit code:
/// `0` success, `1` the task ran and failed, `2` a usage error. A seam
/// rather than a closed mode because the work belongs to the companion that
/// owns the types it touches (GP 1): the platform knows only that a task
/// exists and how to start it.
[<Sealed>]
type OperatorTask(name: string, summary: string, run: IServiceProvider -> string list -> Async<string * int>) =
    member _.Name = name
    member _.Summary = summary
    member _.Run(services: IServiceProvider, args: string list) = run services args

/// The actor recorded on a `--describe` read, for the reason
/// `CliVerificationActor` gives.
[<Literal>]
let CliDescribeActor = "cli:--describe"

/// What the `--describe` arm calls to render the documents.
///
/// A seam rather than a direct call because the arm sits in
/// `SDK.Server.compose`, which compiles BEFORE the composition-inspector
/// types the documents project; `ServerApp.run` — which compiles after
/// them — registers the renderer, the same way it registers the
/// inspector snapshot. A host composed through `compose` directly
/// registers none, and the arm says so rather than emitting an empty
/// description. `Render` takes the built provider, the requested sections
/// and the requested panel, and returns the JSON with the process exit
/// code, or a usage error.
[<Sealed>]
type DescribeRenderer(render: IServiceProvider -> string list -> string option -> Async<Result<string * int, string>>) =
    member _.Render(services: IServiceProvider, sections: string list, panel: string option) =
        render services sections panel

/// Whether `flag` appears anywhere in `argv`, compared case-insensitively.
let private hasFlag (flag: string) (argv: string seq) : bool =
    argv
    |> Seq.exists (fun a -> String.Equals(a, flag, StringComparison.OrdinalIgnoreCase))

/// Modifier for `--print-config`: print only the keys some
/// layer actually supplied a value for, dropping every key still sitting
/// on its declared default. On a surface of several hundred keys that is
/// the difference between a dump an operator scrolls past and a review
/// artefact they can read.
///
/// A modifier rather than a mode of its own: it never changes what is
/// resolved, only how much of it is printed, and `detect` stays a total
/// function over argv with the same answers it had before.
[<Literal>]
let DiffFlag = "--diff"

/// Whether `--diff` accompanies `--print-config` in this argv.
let diffRequested (argv: string seq) : bool = hasFlag DiffFlag argv

/// Modifier for `--print-config`, `--validate-config` and `--health`: print
/// the same answer as one JSON document on stdout (`renderConfigReportJson`,
/// `renderValidationJson`, `renderHealthJson`) instead of the text report,
/// so a tool can read it. The document is the whole of stdout: what the
/// process logs goes to the error stream (`ConfigResolver.DocumentOutput`).
/// A modifier for the reason `--diff` is one: it changes how the answer is
/// printed, never what is resolved or judged, and the exit code is the text
/// form's.
[<Literal>]
let JsonFlag = ConfigResolver.JsonFlag

/// Whether `--json` accompanies a mode in this argv.
let jsonRequested (argv: string seq) : bool = hasFlag JsonFlag argv

/// The actor recorded on a `--verify-deployment` audited read. A CI
/// invocation has no authenticated principal, and naming one would be a
/// claim the process cannot support — so the row says plainly which
/// surface the read came through.
[<Literal>]
let CliVerificationActor = "cli:--verify-deployment"

/// Detect the mode from a process argv. Pure + testable. Precedence when
/// more than one flag is somehow present: `--print-config`, then
/// `--validate-config`, then `--verify-deployment`, then `--describe`, then
/// `--health`, then `--operator-task` — safest-and-never-
/// fails first, so a confused invocation degrades toward the action that
/// cannot report a false verdict. Any unrecognised argv ⇒ `NormalBoot`,
/// so the flags an SDK consumer's own composition root may already parse
/// pass straight through.
let detect (argv: string seq) : StartupMode =
    let has (flag: string) = hasFlag flag argv

    if has PrintConfigFlag then PrintConfig
    elif has ValidateConfigFlag then ValidateConfig
    elif has VerifyDeploymentFlag then VerifyDeployment
    elif has DescribeFlag then Describe
    elif has HealthFlag then Health
    elif has OperatorTaskFlag then RunOperatorTask
    else NormalBoot

/// The live process mode, read from `Environment.GetCommandLineArgs()`.
/// (`GetCommandLineArgs()[0]` is the executable path — `detect` only
/// looks for the two flags, so the argv[0] entry is inert.)
let current () : StartupMode =
    detect (Environment.GetCommandLineArgs())

[<Literal>]
let private RedactedMarker = "<redacted>"

/// The value a layer supplied for `d` (an environment variable, else the
/// deployment configuration manifest, else a configuration profile), as a
/// report shows it: a setting a check withholds from the readers because
/// its value is outside its rule is still shown with that value.
let private supplied (d: ConfigKeyDescriptor) : string option =
    ConfigResolution.trySupplied d.EnvVar |> Option.map fst

/// The layer that supplied `d`'s value, or the default.
let private suppliedSource (d: ConfigKeyDescriptor) : ConfigResolution.ConfigSource =
    match ConfigResolution.trySupplied d.EnvVar with
    | Some(_, source) -> source
    | None -> ConfigResolution.DefaultConfigSource

/// The effective value of one config key for `--print-config`: whatever
/// the resolution seam supplies (an environment variable, else the
/// deployment configuration manifest), else the declared default tagged
/// `(default)`, else `(unset)`. Secrets that are *set* are redacted; an
/// unset secret shows its (non-sensitive) default / unset marker so the
/// operator still sees whether it took effect.
let effectiveValue (d: ConfigKeyDescriptor) : string =
    match supplied d with
    | None ->
        match d.Default with
        | Some def -> sprintf "%s  (default)" def
        | None -> "(unset)"
    | Some _ when d.IsSecret -> RedactedMarker
    | Some v -> v

/// The value and the layer that supplied it. Provenance
/// answers the question `--print-config` was always really being asked:
/// not "what is this set to" but "why is it set to that".
///
/// Only the two layers this process can observe are reported — a
/// consumer literal never traverses a reader at all, and an overrides
/// record is applied above the seam by the reader that owns it, so
/// neither is visible from here. Saying `default` where a literal in
/// fact won would be a false claim, so the trailing note on the report
/// says plainly what the column does and does not cover.
let effectiveEntry (d: ConfigKeyDescriptor) : string * ConfigResolution.ConfigSource =
    effectiveValue d, suppliedSource d

/// What the host does with the value a layer supplied for `d`, for a
/// setting the registry declares: the reason it is outside the setting's
/// rule (the host refuses to start with it), and the token the host reads
/// in place of it (`ConfigKey.replacedBy`). Both `None` for a value the
/// host reads as supplied.
let judgement (d: ConfigKeyDescriptor) : string option * string option =
    match ConfigKeys.tryKey d.EnvVar with
    | Some key -> ConfigKey.ruleViolation key (supplied d), ConfigKey.replacedBy key (supplied d)
    | None -> None, None

/// The keys a report prints: every one, or under `diffOnly` only those
/// some layer supplied a value for.
let private shownKeys (diffOnly: bool) (keys: ConfigKeyDescriptor list) : ConfigKeyDescriptor list =
    if diffOnly then
        keys
        |> List.filter (fun k -> suppliedSource k <> ConfigResolution.DefaultConfigSource)
    else
        keys

/// Render the effective-config dump grouped by category (same section
/// order as the reference doc), each key carrying the layer its value
/// came from. Pure with respect to its argument so a test can assert on
/// it; it reads the installed manifest, which a test installs and clears.
///
/// `diffOnly` drops every key still sitting on its declared default,
/// leaving exactly the deployment's stated deviations from stock.
let renderConfigReport (diffOnly: bool) (keys: ConfigKeyDescriptor list) : string =
    let sb = StringBuilder()

    sb.AppendLine(
        if diffOnly then
            "── Effective configuration, non-defaults only (--print-config --diff) ──"
        else
            "── Effective configuration (--print-config) ──"
    )
    |> ignore

    sb.AppendLine "" |> ignore

    match ConfigResolution.snapshot () with
    | Some m ->
        sb.AppendLine(sprintf "Manifest: %s" m.Path) |> ignore
        sb.AppendLine(sprintf "Manifest sha256: %s" m.Hash) |> ignore
    | None ->
        sb.AppendLine
            "Manifest: none loaded (every value below came from the environment, a profile, or a declared default)."
        |> ignore

    // The imported posture, in the header rather than only in
    // the per-key `[source]` column: an operator scanning the report needs
    // to know a profile is in force before they read a value it supplied.
    match ConfigResolution.profile () with
    | Some p ->
        sb.AppendLine(
            sprintf
                "Profile: %s (selected by %s, %d key(s))"
                p.Name
                (ConfigResolution.ProfileSelection.describe p.SelectedBy)
                (Map.count p.Values)
        )
        |> ignore
    | None -> sb.AppendLine "Profile: none imported." |> ignore

    sb.AppendLine "" |> ignore

    let shown = shownKeys diffOnly keys

    let orderedCategories =
        shown
        |> List.fold
            (fun acc k ->
                if List.contains k.Category acc then
                    acc
                else
                    acc @ [ k.Category ])
            []

    if shown.IsEmpty then
        sb.AppendLine "  (no key is set by any layer — this deployment runs entirely on declared defaults.)"
        |> ignore

        sb.AppendLine "" |> ignore

    for category in orderedCategories do
        sb.AppendLine(sprintf "[%s]" category) |> ignore

        for k in shown |> List.filter (fun k -> k.Category = category) |> List.sortBy _.EnvVar do
            let value, source = effectiveEntry k

            let note =
                match judgement k with
                | Some _, _ -> "  (outside its rule: the host refuses to start with it)"
                | None, Some token -> sprintf "  (not recognised: the host uses the default, %s)" token
                | None, None -> ""

            sb.AppendLine(sprintf "  %s = %s  [%s]%s" k.EnvVar value (ConfigResolution.ConfigSource.label source) note)
            |> ignore

        sb.AppendLine "" |> ignore

    sb.AppendLine "Secrets are shown as <redacted>. Values marked (default) are not set by any layer."
    |> ignore

    sb.AppendLine
        "A value marked 'outside its rule' is one the host refuses to start with (--validate-config reports it as an error); one marked 'not recognised' is replaced by the default named."
    |> ignore

    sb.AppendLine
        "The [source] column reports the layer this process resolved the value from: env, manifest, profile:<name>, or default. A value written as a literal in composition-root code, or supplied by an overrides record, is applied above this seam and reads as 'default' here."
    |> ignore

    sb.ToString()

/// Render the full effective-config dump. Preserved shape for callers
/// that predate the `--diff` modifier.
let renderEffectiveConfig (keys: ConfigKeyDescriptor list) : string = renderConfigReport false keys

/// Render the preflight outcome summary for `--validate-config`. Lists
/// every validator's status; pure for testability.
let renderValidationSummary (outcomes: ValidatorOutcome list) : string =
    let sb = StringBuilder()
    sb.AppendLine "── Config validation (--validate-config) ──" |> ignore

    if outcomes.IsEmpty then
        sb.AppendLine "  No config validators registered." |> ignore
    else
        for o in outcomes |> List.sortBy _.Name do
            match o.Result with
            | Ok -> sb.AppendLine(sprintf "  [OK]    %s (%dms)" o.Name o.ElapsedMs) |> ignore
            | Warning msg -> sb.AppendLine(sprintf "  [WARN]  %s — %s" o.Name msg) |> ignore
            | Error msg -> sb.AppendLine(sprintf "  [ERROR] %s — %s" o.Name msg) |> ignore

    let count status =
        outcomes
        |> List.filter (fun o -> ValidationResult.status o.Result = status)
        |> List.length

    sb.AppendLine(
        sprintf
            "  %d validator(s): %d ok, %d warning(s), %d error(s)."
            outcomes.Length
            (count "Ok")
            (count "Warning")
            (count "Error")
    )
    |> ignore

    // The same context the refusal summary carries, on the
    // path that reports a PASS too. `--validate-config` is where an
    // operator checks a profile before deploying it, so the run has to
    // say which posture it just validated.
    ConfigResolution.profileContextLine ()
    |> Option.iter (fun line -> sb.AppendLine("").AppendLine(line) |> ignore)

    sb.ToString()

/// One JSON document, written with `body` into an object, indented, members
/// in the order `body` writes them.
let private jsonDocument (body: Utf8JsonWriter -> unit) : string =
    use stream = new MemoryStream()

    (use writer = new Utf8JsonWriter(stream, JsonWriterOptions(Indented = true))
     writer.WriteStartObject()
     body writer
     writer.WriteEndObject())

    Encoding.UTF8.GetString(stream.ToArray())

let private writeOptionalString (writer: Utf8JsonWriter) (name: string) (value: string option) =
    match value with
    | Some v -> writer.WriteString(name, v)
    | None -> writer.WriteNull name

/// The `--print-config --json` document: the report `renderConfigReport`
/// prints, as one JSON object. `kind` is `effectiveConfiguration`;
/// `manifest` (`path`, `sha256`) and `profile` (`name`, `selectedBy`) are
/// null when none is loaded; `diffOnly` says whether `--diff` narrowed
/// `settings`. Each setting carries `name`, `category`, `secret`, `set`
/// (whether a layer supplied a value), `source` (the layer, as the text
/// report's `[source]` column spells it) and, for a setting that is not a
/// secret only, `value`: the resolved value, else the declared default,
/// else null. **A secret carries no `value` member at all**, set or not,
/// so no part of one can reach the document. `outsideRule` says whether
/// the value a layer supplied is outside the setting's rule, so the host
/// refuses to start with it; `replacedBy` is the token the host reads in
/// place of a supplied value it does not recognise (the setting's
/// default), else null.
let renderConfigReportJson (diffOnly: bool) (keys: ConfigKeyDescriptor list) : string =
    jsonDocument (fun w ->
        w.WriteString("kind", "effectiveConfiguration")
        w.WriteBoolean("diffOnly", diffOnly)

        match ConfigResolution.snapshot () with
        | Some m ->
            w.WriteStartObject "manifest"
            w.WriteString("path", m.Path)
            w.WriteString("sha256", m.Hash)
            w.WriteEndObject()
        | None -> w.WriteNull "manifest"

        match ConfigResolution.profile () with
        | Some p ->
            w.WriteStartObject "profile"
            w.WriteString("name", p.Name)
            w.WriteString("selectedBy", ConfigResolution.ProfileSelection.describe p.SelectedBy)
            w.WriteEndObject()
        | None -> w.WriteNull "profile"

        w.WriteStartArray "settings"

        for k in shownKeys diffOnly keys do
            let source = suppliedSource k
            let violation, replacedBy = judgement k
            w.WriteStartObject()
            w.WriteString("name", k.EnvVar)
            w.WriteString("category", k.Category)
            w.WriteBoolean("secret", k.IsSecret)
            w.WriteBoolean("set", source <> ConfigResolution.DefaultConfigSource)
            w.WriteString("source", ConfigResolution.ConfigSource.label source)

            if not k.IsSecret then
                writeOptionalString w "value" (supplied k |> Option.orElse k.Default)

            w.WriteBoolean("outsideRule", violation.IsSome)
            writeOptionalString w "replacedBy" replacedBy
            w.WriteEndObject()

        w.WriteEndArray())

/// The `--validate-config --json` document: the validators that ran and
/// what each answered. `kind` is `configValidation`; `outcome` is `pass`
/// when no validator answered an error (the run exits 0) and `fail`
/// otherwise (it exits 1); `counts` holds `ok`, `warning` and `error`; each
/// of `validators`, sorted by name, carries `name`, `status` (`ok`,
/// `warning` or `error`), `message` (null for `ok`) and `elapsedMs`;
/// `profile` is the line naming the configuration profile in force, or null.
let renderValidationJson (outcomes: ValidatorOutcome list) : string =
    let count status =
        outcomes
        |> List.filter (fun o -> ValidationResult.status o.Result = status)
        |> List.length

    jsonDocument (fun w ->
        w.WriteString("kind", "configValidation")
        w.WriteString("outcome", (if count "Error" = 0 then "pass" else "fail"))
        w.WriteStartObject "counts"
        w.WriteNumber("ok", count "Ok")
        w.WriteNumber("warning", count "Warning")
        w.WriteNumber("error", count "Error")
        w.WriteEndObject()
        w.WriteStartArray "validators"

        for o in outcomes |> List.sortBy _.Name do
            w.WriteStartObject()
            w.WriteString("name", o.Name)

            match o.Result with
            | Ok ->
                w.WriteString("status", "ok")
                w.WriteNull "message"
            | Warning msg ->
                w.WriteString("status", "warning")
                w.WriteString("message", msg)
            | Error msg ->
                w.WriteString("status", "error")
                w.WriteString("message", msg)

            w.WriteNumber("elapsedMs", o.ElapsedMs)
            w.WriteEndObject()

        w.WriteEndArray()
        writeOptionalString w "profile" (ConfigResolution.profileContextLine ()))

/// Write one JSON document to stdout (the `--json` form of a mode, and
/// `--describe`), on stdout alone: under a document check what the process
/// logs was routed to the error stream when its configuration was installed
/// (`ConfigResolver.DocumentOutput`). The caller terminates the process
/// immediately after.
let printJson (json: string) : unit =
    let out = ConfigResolver.DocumentOutput.writer ()
    out.WriteLine json
    out.Flush()

/// Print the effective config to stdout (the `--print-config` action).
/// Uses the logger so the output rides the same stream as the rest of
/// startup, then flushes — the caller terminates the process immediately
/// after.
let printEffectiveConfig (logger: ILogger) (keys: ConfigKeyDescriptor list) : unit =
    logger.Info(renderEffectiveConfig keys)
    Console.Out.Flush()

/// Print the effective config, honouring the `--diff` modifier (the
/// `--print-config` action).
let printConfigReport (logger: ILogger) (diffOnly: bool) (keys: ConfigKeyDescriptor list) : unit =
    logger.Info(renderConfigReport diffOnly keys)
    Console.Out.Flush()

/// Print the validation summary (the success branch of
/// `--validate-config`; the failure branch never reaches here because
/// `ConfigValidatorAggregator.validate` raises on the first `Error`).
let printValidationSummary (logger: ILogger) (outcomes: ValidatorOutcome list) : unit =
    logger.Info(renderValidationSummary outcomes)
    Console.Out.Flush()

/// The exit code of `--health` when the running host answers ready.
[<Literal>]
let HealthyExitCode = 0

/// The exit code of `--health` when the running host answers, not ready.
[<Literal>]
let UnhealthyExitCode = 1

/// The exit code of `--health` when no host answers at the address. Not 2,
/// which `--describe` and `--operator-task` give a usage error, and not
/// `ConfigResolver.StartRefusalExitCode`.
[<Literal>]
let UnreachableExitCode = 3

/// How long `--health` waits for the running host to answer.
let HealthTimeout = TimeSpan.FromSeconds 10.0

/// What `--health` learned of the running host.
[<RequireQualifiedAccess>]
type HealthOutcome =
    /// The readiness endpoint answered with a success status: every probe
    /// `Healthy`, or the worst `Degraded`.
    | Healthy
    /// The readiness endpoint answered with any other status (`503` when a
    /// probe is `Unhealthy`).
    | Unhealthy
    /// No host answered at the address: nothing listening, no answer within
    /// `HealthTimeout`, or a process that binds no listener.
    | Unreachable

/// One `--health` reading: the address asked, the outcome, and what the
/// host said. Carries the names of the probes that were not healthy, never
/// a probe's message, and no setting's value.
type HealthReading = {
    /// The readiness endpoint asked.
    Url: string
    Outcome: HealthOutcome
    /// The HTTP status the host answered with, when one answered.
    HttpStatus: int option
    /// The status word the readiness endpoint reported (`Healthy`,
    /// `Degraded`, `Unhealthy`), when its body carried one.
    Status: string option
    /// The probes the readiness endpoint reported other than `Healthy`.
    NotHealthy: string list
    /// Why no host answered, when none did.
    Reason: string option
}

/// The exit code a reading ends `--health` with.
let healthExitCode (reading: HealthReading) : int =
    match reading.Outcome with
    | HealthOutcome.Healthy -> HealthyExitCode
    | HealthOutcome.Unhealthy -> UnhealthyExitCode
    | HealthOutcome.Unreachable -> UnreachableExitCode

/// The readiness endpoint of a host listening at `listenUrl`, one of its
/// listen plan's URLs (`ServerBinding.ListenPlan`). A host bound on every
/// interface (`0.0.0.0`, `::`, `*`, `+`) is asked on loopback.
let readinessUrl (listenUrl: string) : string =
    let trimmed = listenUrl.Trim()

    let scheme, rest =
        match trimmed.IndexOf "://" with
        | -1 -> "http", trimmed
        | i -> trimmed.Substring(0, i), trimmed.Substring(i + 3)

    let authority =
        match rest.IndexOf '/' with
        | -1 -> rest
        | i -> rest.Substring(0, i)

    let host, port =
        if authority.StartsWith "[" then
            match authority.IndexOf ']' with
            | -1 -> authority, ""
            | i -> authority.Substring(0, i + 1), authority.Substring(i + 1)
        else
            match authority.LastIndexOf ':' with
            | -1 -> authority, ""
            | i -> authority.Substring(0, i), authority.Substring i

    let asked =
        match host with
        | "0.0.0.0"
        | "*"
        | "+" -> "127.0.0.1"
        | "[::]" -> "[::1]"
        | other -> other

    sprintf "%s://%s%s%s" scheme asked port ConfigurePipeline.ReadinessPath

/// The status word and the probes not `Healthy` that a readiness body
/// reports (`HealthCheckResponseWriter`'s shape), or nothing when the body
/// is not that shape.
let private readinessBody (body: string) : string option * string list =
    try
        use doc = JsonDocument.Parse body
        let root = doc.RootElement

        let text (e: JsonElement) (name: string) =
            match e.TryGetProperty name with
            | true, v when v.ValueKind = JsonValueKind.String -> Some(v.GetString())
            | _ -> None

        let notHealthy =
            match root.TryGetProperty "checks" with
            | true, checks when checks.ValueKind = JsonValueKind.Array -> [
                for c in checks.EnumerateArray() do
                    match text c "name", text c "status" with
                    | Some name, Some status when status <> "Healthy" -> name
                    | _ -> ()
              ]
            | _ -> []

        text root "status", notHealthy
    with :? JsonException ->
        None, []

/// A reading of a process that binds no listener, so has no readiness
/// endpoint to ask.
let noListener: HealthReading = {
    Url = ""
    Outcome = HealthOutcome.Unreachable
    HttpStatus = None
    Status = None
    NotHealthy = []
    Reason = Some "this host binds no HTTP listener, so it serves no readiness endpoint to ask"
}

/// Ask the readiness endpoint at `url` with `client`. A host that answers
/// with a success status is `Healthy`, with any other status `Unhealthy`;
/// no answer (a refused connection, no answer within the client's timeout)
/// is `Unreachable`, with the reason.
let probeHealth (client: Net.Http.HttpClient) (url: string) : Async<HealthReading> = async {
    let unreachable (reason: string) = {
        Url = url
        Outcome = HealthOutcome.Unreachable
        HttpStatus = None
        Status = None
        NotHealthy = []
        Reason = Some reason
    }

    try
        use! response = client.GetAsync url |> Async.AwaitTask
        let! body = response.Content.ReadAsStringAsync() |> Async.AwaitTask
        let status, notHealthy = readinessBody body

        return {
            Url = url
            Outcome =
                if response.IsSuccessStatusCode then
                    HealthOutcome.Healthy
                else
                    HealthOutcome.Unhealthy
            HttpStatus = Some(int response.StatusCode)
            Status = status
            NotHealthy = notHealthy
            Reason = None
        }
    with ex ->
        // A faulted task arrives wrapped; the cause is what says why no host
        // answered.
        let rec cause (e: exn) =
            match e with
            | :? AggregateException as a when a.InnerExceptions.Count = 1 -> cause a.InnerExceptions[0]
            | e -> e

        match cause ex with
        | :? Net.Http.HttpRequestException as e -> return unreachable e.Message
        | :? UriFormatException as e -> return unreachable e.Message
        | :? Threading.Tasks.TaskCanceledException ->
            return unreachable (sprintf "no answer within %.0f seconds" client.Timeout.TotalSeconds)
        | other -> return raise other
}

let private outcomeToken (outcome: HealthOutcome) =
    match outcome with
    | HealthOutcome.Healthy -> "healthy"
    | HealthOutcome.Unhealthy -> "unhealthy"
    | HealthOutcome.Unreachable -> "unreachable"

/// The `--health` text report: one line, the outcome first.
let renderHealth (reading: HealthReading) : string =
    let answered () =
        sprintf
            "%s answered %d%s"
            reading.Url
            (Option.defaultValue 0 reading.HttpStatus)
            (reading.Status |> Option.map (sprintf " (%s)") |> Option.defaultValue "")

    match reading.Outcome with
    | HealthOutcome.Healthy -> sprintf "health: healthy - %s" (answered ())
    | HealthOutcome.Unhealthy ->
        match reading.NotHealthy with
        | [] -> sprintf "health: unhealthy - %s" (answered ())
        | names -> sprintf "health: unhealthy - %s; not healthy: %s" (answered ()) (String.concat ", " names)
    | HealthOutcome.Unreachable ->
        let at =
            if reading.Url = "" then
                ""
            else
                sprintf " at %s" reading.Url

        sprintf "health: no host answered%s - %s" at (Option.defaultValue "no reason given" reading.Reason)

/// The `--health --json` document: `kind` is `hostHealth`; `outcome` is
/// `healthy`, `unhealthy` or `unreachable`; `url` the readiness endpoint
/// asked (null for a process that binds no listener); `httpStatus` and
/// `status` what the host answered, else null; `notHealthy` the probes it
/// reported other than `Healthy`; `reason` why no host answered, else null.
let renderHealthJson (reading: HealthReading) : string =
    jsonDocument (fun w ->
        w.WriteString("kind", "hostHealth")
        w.WriteString("outcome", outcomeToken reading.Outcome)
        writeOptionalString w "url" (if reading.Url = "" then None else Some reading.Url)

        match reading.HttpStatus with
        | Some code -> w.WriteNumber("httpStatus", code)
        | None -> w.WriteNull "httpStatus"

        writeOptionalString w "status" reading.Status
        w.WriteStartArray "notHealthy"

        for name in reading.NotHealthy do
            w.WriteStringValue name

        w.WriteEndArray()
        writeOptionalString w "reason" reading.Reason)