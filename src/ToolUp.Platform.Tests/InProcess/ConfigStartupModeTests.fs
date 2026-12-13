module ToolUp.Platform.Tests.InProcess.ConfigStartupModeTests

open System
open System.Text.Json
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.Compose.ConfigValidatorAggregator
open ToolUp.Platform.ConfigKeys
open ToolUp.Platform.Compose.StartupModes
open ToolUp.Platform.Config

// ─── --print-config / --validate-config startup modes ────────────────
//
// Covers the flag detection, the effective-config redaction, the
// validation summary rendering, the `--json` form of both, and the
// exit-code contract that the `SDK.Server.compose` tail relies on:
//
//   * a good config → `runConfigPreflight` / `validate` returns without
//     throwing → compose calls `exit 0`.
//   * a bad config  → `validate` raises `ConfigPreflightFailedException`,
//     a start refusal → it escapes compose / run / main and the process
//     exits with `ConfigResolver.StartRefusalExitCode`, having bound no
//     listener.

let private mkValidator (name: string) (body: unit -> Async<ValidationResult>) =
    { new IConfigValidator with
        member _.Name = name
        member _.Timeout = TimeSpan.FromSeconds 1.0
        member _.Validate() = body ()
    }

/// Run `body` with one env var temporarily set, restoring the prior value
/// (Expecto runs cases on a shared process, so leaking an env var would
/// contaminate a sibling test).
let private withEnv (name: string) (value: string option) (body: unit -> unit) =
    let prior = Environment.GetEnvironmentVariable name

    try
        Environment.SetEnvironmentVariable(name, Option.toObj value)
        body ()
    finally
        Environment.SetEnvironmentVariable(name, prior)

let private validatorServices (validators: (string * ValidationResult) list) =
    let services = ServiceCollection()

    for name, result in validators do
        services.AddSingleton<IConfigValidator>(mkValidator name (fun () -> async { return result }))
        |> ignore

    services

/// Run `body` with each of `pairs` set in the environment, restoring every
/// prior value and withholding nothing after, whatever `body` withheld.
let private withRuled (pairs: (string * string) list) (body: unit -> unit) =
    let priors = [ for n, _ in pairs -> n, Environment.GetEnvironmentVariable n ]

    try
        for n, v in pairs do
            Environment.SetEnvironmentVariable(n, v)

        body ()
    finally
        ConfigResolution.withhold Set.empty

        for n, v in priors do
            Environment.SetEnvironmentVariable(n, v)

/// The entry of a `--print-config --json` document's `settings` for `name`.
let private settingIn (doc: JsonElement) (name: string) =
    doc.GetProperty("settings").EnumerateArray()
    |> Seq.tryFind (fun s -> s.GetProperty("name").GetString() = name)

let private hasMember (name: string) (e: JsonElement) =
    let mutable ignored = Unchecked.defaultof<JsonElement>
    e.TryGetProperty(name, &ignored)

let tests =
    testList "ConfigStartupMode" [
        testCase "detect maps the flags to modes; anything else is NormalBoot"
        <| fun _ ->
            Expect.equal (detect [ "/path/app.dll"; "--print-config" ]) PrintConfig "print flag"
            Expect.equal (detect [ "app"; "--validate-config" ]) ValidateConfig "validate flag"
            Expect.equal (detect [ "app"; "--PRINT-CONFIG" ]) PrintConfig "flag is case-insensitive"
            Expect.equal (detect [ "app" ]) NormalBoot "no flag → NormalBoot"
            Expect.equal (detect [ "app"; "--serve"; "--port=5000" ]) NormalBoot "unknown args pass through"

            Expect.equal
                (detect [ "app"; "--print-config"; "--validate-config" ])
                PrintConfig
                "print wins when both present (never-fails action)"

        testCase "renderEffectiveConfig redacts set secrets and shows set/unset non-secrets"
        <| fun _ ->
            // A set secret → redacted (the literal value must not appear).
            withEnv Names.adminToken (Some "super-secret-token-value") (fun () ->
                // A set non-secret → shown verbatim.
                withEnv Names.logLevel (Some "Debug") (fun () ->
                    // An unset key → its default / unset marker.
                    withEnv Names.blobStorage None (fun () ->
                        let dump = renderEffectiveConfig all

                        Expect.isFalse
                            (dump.Contains "super-secret-token-value")
                            "a set secret value must never appear in the dump"

                        Expect.stringContains dump "TOOLUP_ADMIN_TOKEN = <redacted>" "set secret is redacted"
                        Expect.stringContains dump "TOOLUP_LOG_LEVEL = Debug" "set non-secret shows its value"

                        Expect.stringContains
                            dump
                            "TOOLUP_BLOB_STORAGE = local  (default)"
                            "unset key shows its default")))

        testCase "effectiveValue: unset key with no default reads (unset)"
        <| fun _ ->
            let noDefault = all |> List.find (fun d -> d.Default.IsNone && not d.IsSecret)

            withEnv noDefault.EnvVar None (fun () ->
                Expect.equal (effectiveValue noDefault) "(unset)" "no env + no default → (unset)")

        testCase "--validate-config contract: good config → preflight returns, summary reports 0 errors"
        <| fun _ ->
            let services = ServiceCollection()

            services.AddSingleton<IConfigValidator>(mkValidator "ok-a" (fun () -> async { return Ok }))
            |> ignore

            services.AddSingleton<IConfigValidator>(
                mkValidator "warn-b" (fun () -> async { return Warning "heads up" })
            )
            |> ignore

            // Same call compose's ValidateConfig arm makes (via
            // runConfigPreflight). A good/warning-only set does NOT throw.
            let outcomes = validate services None false
            let summary = renderValidationSummary outcomes

            Expect.stringContains summary "0 error(s)" "good config reports zero errors → exit 0"
            Expect.stringContains summary "[OK]    ok-a" "ok validator listed"
            Expect.stringContains summary "[WARN]  warn-b" "warning validator listed"

        testCase "--validate-config contract: bad config → preflight raises (the non-zero-exit path)"
        <| fun _ ->
            let services = ServiceCollection()

            services.AddSingleton<IConfigValidator>(mkValidator "ok-a" (fun () -> async { return Ok }))
            |> ignore

            services.AddSingleton<IConfigValidator>(
                mkValidator "bad-b" (fun () -> async { return Error "missing required secret" })
            )
            |> ignore

            // The throw is exactly what escapes compose / run / main to
            // produce a non-zero process exit without booting.
            Expect.throwsT<ConfigPreflightFailedException>
                (fun () -> validate services None false |> ignore)
                "an Error-returning validator aborts validate, yielding the non-zero exit"

        testCase "--json is a modifier: it changes no mode, and is detected in any letter case"
        <| fun _ ->
            Expect.equal (detect [ "app"; "--validate-config"; "--json" ]) ValidateConfig "still validate"
            Expect.equal (detect [ "app"; "--print-config"; "--json" ]) PrintConfig "still print"
            Expect.equal (detect [ "app"; "--json" ]) NormalBoot "alone, it selects no mode"
            Expect.isTrue (jsonRequested [ "app"; "--print-config"; "--JSON" ]) "detected case-insensitively"
            Expect.isFalse (jsonRequested [ "app"; "--print-config" ]) "absent → the text form"

        testCase "--print-config --json carries every setting, its layer, and a value for a non-secret only"
        <| fun _ ->
            withEnv Names.adminToken (Some "super-secret-token-value") (fun () ->
                withEnv Names.logLevel (Some "Debug") (fun () ->
                    withEnv Names.blobStorage None (fun () ->
                        let json = renderConfigReportJson false all
                        use parsed = JsonDocument.Parse json
                        let doc = parsed.RootElement

                        Expect.equal (doc.GetProperty("kind").GetString()) "effectiveConfiguration" "kind"
                        Expect.isFalse (doc.GetProperty("diffOnly").GetBoolean()) "the whole dump"

                        Expect.equal
                            (doc.GetProperty("settings").GetArrayLength())
                            all.Length
                            "one entry per registered key"

                        let secret = settingIn doc Names.adminToken |> Option.get
                        Expect.isTrue (secret.GetProperty("secret").GetBoolean()) "the secret is marked"
                        Expect.isTrue (secret.GetProperty("set").GetBoolean()) "and set"
                        Expect.equal (secret.GetProperty("source").GetString()) "env" "by the environment"
                        Expect.isFalse (hasMember "value" secret) "a secret carries no value member"

                        let level = settingIn doc Names.logLevel |> Option.get
                        Expect.equal (level.GetProperty("value").GetString()) "Debug" "a set non-secret"

                        let blob = settingIn doc Names.blobStorage |> Option.get
                        Expect.isFalse (blob.GetProperty("set").GetBoolean()) "an unset key is not set"
                        Expect.equal (blob.GetProperty("source").GetString()) "default" "it sits on its default"
                        Expect.equal (blob.GetProperty("value").GetString()) "local" "whose value is printed"

                        let diff = renderConfigReportJson true all
                        use diffParsed = JsonDocument.Parse diff

                        let names = [
                            for s in diffParsed.RootElement.GetProperty("settings").EnumerateArray() ->
                                s.GetProperty("name").GetString()
                        ]

                        Expect.contains names Names.logLevel "--diff keeps a set key"
                        Expect.isFalse (List.contains Names.blobStorage names) "--diff drops a key on its default")))

        testCase "no secret's value reaches either form of --print-config, set or not"
        <| fun _ ->
            let secrets = all |> List.filter _.IsSecret
            Expect.isNonEmpty secrets "the registry declares secrets to hold"

            let rec withSecrets (remaining: ConfigKeyDescriptor list) (body: unit -> unit) =
                match remaining with
                | [] -> body ()
                | k :: rest ->
                    withEnv k.EnvVar (Some(sprintf "planted-%s-value" k.EnvVar)) (fun () -> withSecrets rest body)

            withSecrets secrets (fun () ->
                for form, text in
                    [
                        "text", renderConfigReport false all
                        "json", renderConfigReportJson false all
                        "json --diff", renderConfigReportJson true all
                    ] do
                    for k in secrets do
                        Expect.isFalse
                            (text.Contains(sprintf "planted-%s-value" k.EnvVar))
                            (sprintf "%s's value appears in the %s form" k.EnvVar form))

        testCase "--validate-config --json reports each validator and the outcome a passing run exits 0 with"
        <| fun _ ->
            let outcomes =
                validate (validatorServices [ "ok-a", Ok; "warn-b", Warning "heads up" ]) None false

            use parsed = JsonDocument.Parse(renderValidationJson outcomes)
            let doc = parsed.RootElement

            Expect.equal (doc.GetProperty("kind").GetString()) "configValidation" "kind"
            Expect.equal (doc.GetProperty("outcome").GetString()) "pass" "no error → pass"
            Expect.equal (doc.GetProperty("counts").GetProperty("warning").GetInt32()) 1 "one warning"
            Expect.equal (doc.GetProperty("counts").GetProperty("error").GetInt32()) 0 "no error"

            let statuses = [
                for v in doc.GetProperty("validators").EnumerateArray() ->
                    v.GetProperty("name").GetString(), v.GetProperty("status").GetString()
            ]

            Expect.equal statuses [ "ok-a", "ok"; "warn-b", "warning" ] "each validator, by name"

        testCase "--validate-config --json reports the failing run from the refusal's own outcomes"
        <| fun _ ->
            let refusal =
                try
                    validate (validatorServices [ "ok-a", Ok; "bad-b", Error "missing required secret" ]) None false
                    |> ignore

                    None
                with :? ConfigPreflightFailedException as ex ->
                    Some ex

            let ex = Expect.wantSome refusal "an Error-returning validator refuses"
            Expect.equal ex.Outcomes.Length 2 "the refusal carries every outcome"

            use parsed = JsonDocument.Parse(renderValidationJson ex.Outcomes)
            let doc = parsed.RootElement

            Expect.equal (doc.GetProperty("outcome").GetString()) "fail" "an error → fail, the exit-1 path"

            let bad =
                doc.GetProperty("validators").EnumerateArray()
                |> Seq.find (fun v -> v.GetProperty("name").GetString() = "bad-b")

            Expect.equal (bad.GetProperty("status").GetString()) "error" "the failing validator"
            Expect.equal (bad.GetProperty("message").GetString()) "missing required secret" "its message"

        testCase "under --validate-config every setting outside its rule is withheld and is one error in both forms"
        <| fun _ ->
            withRuled [ Names.usageMetering, "bogus"; Names.requireHttps, "maybe" ] (fun () ->
                ConfigResolver.admitRules [ "app"; ValidateConfigFlag; JsonFlag ]

                for name in [ Names.usageMetering; Names.requireHttps ] do
                    Expect.contains (ConfigResolution.withheld ()) name (sprintf "%s is withheld" name)
                    Expect.isNone (ConfigResolution.tryValue name) (sprintf "%s reads as unset" name)

                    Expect.isSome
                        (ConfigResolution.trySupplied name)
                        (sprintf "%s is still what its layer supplied" name)

                let services = validatorServices [ "ok-a", Ok ]

                for v in ConfigResolver.ruleValidators () do
                    services.AddSingleton<IConfigValidator>(v) |> ignore

                // Structural: skipping the external probes does not skip them.
                let refusal =
                    try
                        validate services None true |> ignore
                        None
                    with :? ConfigPreflightFailedException as ex ->
                        Some ex

                let ex =
                    Expect.wantSome refusal "a setting outside its rule fails the check (exit 1)"

                use parsed = JsonDocument.Parse(renderValidationJson ex.Outcomes)
                let doc = parsed.RootElement
                let text = renderValidationSummary ex.Outcomes
                Expect.equal (doc.GetProperty("outcome").GetString()) "fail" "the JSON form fails"
                Expect.equal (doc.GetProperty("counts").GetProperty("error").GetInt32()) 2 "one error per setting"

                for name, rule in
                    [
                        Names.usageMetering, "enabled, on, yes, disabled, no, off"
                        Names.requireHttps, "1, on"
                    ] do
                    let entry =
                        doc.GetProperty("validators").EnumerateArray()
                        |> Seq.find (fun v ->
                            v.GetProperty("name").GetString() = ConfigResolver.RuleValidatorPrefix + name)

                    let message = entry.GetProperty("message").GetString()
                    Expect.equal (entry.GetProperty("status").GetString()) "error" (sprintf "%s is an error" name)
                    Expect.stringContains message name "the message names the setting"
                    Expect.stringContains message rule "and its rule"
                    Expect.stringContains text message "the text form says the same"
                    Expect.stringContains text "[ERROR]" "as an error")

        testCase "a start that is not a check refuses every setting outside its rule, with the check's message"
        <| fun _ ->
            withRuled [ Names.usageMetering, "bogus"; Names.requireHttps, "maybe" ] (fun () ->
                let refusal =
                    try
                        ConfigResolver.admitRules [ "app" ]
                        None
                    with :? ConfigResolver.StartRefusedException as ex ->
                        Some ex

                let ex = Expect.wantSome refusal "a plain start refuses"
                Expect.isEmpty (ConfigResolution.withheld ()) "nothing is withheld from a start"
                let violations = ConfigResolver.ruleViolations ()
                Expect.equal violations.Length 2 "both settings"

                for _, why in violations do
                    Expect.stringContains ex.Message why "the refusal carries the check's message"

                Expect.equal
                    (ConfigResolver.StartRefusal.messageOf ex)
                    (Some ex.Message)
                    "the refusal ends the process with its message")

        testCase "every refused start ends with one stated code between 1 and 255 that no check names"
        <| fun _ ->
            Expect.equal ConfigResolver.StartRefusalExitCode 78 "the configuration-error code"

            let refusals: exn list = [
                ConfigResolver.StartRefusedException "a setting outside its rule"
                ConfigResolver.ConfigManifestException "a manifest it cannot load"
                ConfigProfiles.ConfigProfileException "an unrecognised configuration profile"
                ConfigPreflightFailedException "a refused combination"
                AggregateException(ConfigResolver.StartRefusedException "wrapped")
            ]

            for ex in refusals do
                Expect.isSome (ConfigResolver.StartRefusal.messageOf ex) (sprintf "%s is a refusal" (ex.GetType().Name))

            for ex in [ InvalidOperationException "a defect" :> exn; Exception "another" ] do
                Expect.isNone (ConfigResolver.StartRefusal.messageOf ex) "any other exception is the runtime's"

        testCase "--print-config shows a setting outside its rule and a defaulted token, in both forms"
        <| fun _ ->
            withRuled [ Names.usageMetering, "bogus"; Names.dataSubjectRequests, "bogus" ] (fun () ->
                ConfigResolver.admitRules [ "app"; PrintConfigFlag ]
                use parsed = JsonDocument.Parse(renderConfigReportJson false all)
                let doc = parsed.RootElement

                let ruled = settingIn doc Names.usageMetering |> Option.get
                Expect.equal (ruled.GetProperty("value").GetString()) "bogus" "the value its layer supplied"
                Expect.equal (ruled.GetProperty("source").GetString()) "env" "and that layer"
                Expect.isTrue (ruled.GetProperty("outsideRule").GetBoolean()) "outside its rule"
                Expect.equal (ruled.GetProperty("replacedBy").ValueKind) JsonValueKind.Null "not replaced"

                let defaulted = settingIn doc Names.dataSubjectRequests |> Option.get
                Expect.equal (defaulted.GetProperty("value").GetString()) "bogus" "the value supplied"
                Expect.isFalse (defaulted.GetProperty("outsideRule").GetBoolean()) "the host accepts it"

                Expect.equal
                    (defaulted.GetProperty("replacedBy").GetString())
                    "disabled"
                    "and replaces it by its default"

                let level = settingIn doc Names.logLevel |> Option.get
                Expect.isFalse (level.GetProperty("outsideRule").GetBoolean()) "a setting read as supplied"
                Expect.equal (level.GetProperty("replacedBy").ValueKind) JsonValueKind.Null "is not replaced"

                let text = renderConfigReport false all

                Expect.stringContains
                    text
                    (sprintf "%s = bogus  [env]  (outside its rule" Names.usageMetering)
                    "the text form marks the setting outside its rule"

                Expect.stringContains
                    text
                    (sprintf
                        "%s = bogus  [env]  (not recognised: the host uses the default, disabled)"
                        Names.dataSubjectRequests)
                    "and the defaulted token")

        testCase "no secret's value reaches a rule's refusal or either form of either report"
        <| fun _ ->
            let secrets = all |> List.filter _.IsSecret
            let planted (name: string) = sprintf "planted-%s-value" name
            let ruled = keys |> List.filter (fun k -> (ConfigKey.ruleTokens k).IsSome)
            Expect.isNonEmpty ruled "the registry declares rules to break"

            // A secret holding a value outside a rule is named and not shown.
            let secretRuled = {
                ruled.Head with
                    EnvVar = "TOOLUP_PLANTED_SECRET"
                    IsSecret = true
            }

            let why =
                ConfigKey.ruleViolation secretRuled (Some(planted secretRuled.EnvVar))
                |> Option.get

            Expect.stringContains why secretRuled.EnvVar "the refusal names the secret"
            Expect.isFalse (why.Contains(planted secretRuled.EnvVar)) "and never shows its value"

            withRuled
                [
                    for k in secrets -> k.EnvVar, planted k.EnvVar
                    for k in ruled -> k.EnvVar, planted k.EnvVar
                ]
                (fun () ->
                    ConfigResolver.admitRules [ "app"; ValidateConfigFlag ]

                    let outcomes = [
                        for v in ConfigResolver.ruleValidators () ->
                            ({
                                Name = v.Name
                                Result = v.Validate() |> Async.RunSynchronously
                                ElapsedMs = 0L
                            }
                            : ValidatorOutcome)
                    ]

                    Expect.equal outcomes.Length ruled.Length "every ruled setting is outside its rule"

                    let refusal =
                        try
                            ConfigResolver.admitRules [ "app" ]
                            ""
                        with :? ConfigResolver.StartRefusedException as ex ->
                            ex.Message

                    for form, text in
                        [
                            "validation text", renderValidationSummary outcomes
                            "validation json", renderValidationJson outcomes
                            "config text", renderConfigReport false all
                            "config json", renderConfigReportJson false all
                            "start refusal", refusal
                        ] do
                        for k in secrets do
                            Expect.isFalse
                                (text.Contains(planted k.EnvVar))
                                (sprintf "%s's value appears in the %s" k.EnvVar form))

        testCase "every token setting the host replaces declares the default it replaces a value by"
        <| fun _ ->
            for k in keys do
                match k.Kind with
                | ConfigKeyKind.EnumKey(choices, Direction.Permissive, fallback) ->
                    let token = Expect.wantSome fallback (sprintf "%s declares a default" k.EnvVar)
                    Expect.contains choices token (sprintf "%s's default is one of its tokens" k.EnvVar)
                    Expect.equal (ConfigKey.replacedBy k (Some "not-a-token")) (Some token) k.EnvVar
                    Expect.isNone (ConfigKey.replacedBy k (Some(token.ToUpperInvariant()))) "a token is read"
                | _ -> Expect.isNone (ConfigKey.replacedBy k (Some "not-a-token")) k.EnvVar
    ]