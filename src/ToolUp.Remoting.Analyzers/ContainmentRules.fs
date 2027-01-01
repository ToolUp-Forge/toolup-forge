namespace ToolUp.Remoting.Analyzers

// =============================================================================
// TUA001–TUA003 & TUA005, the containment rules
// =============================================================================
//
// Four syntactic rules, each the compile-time half of a runtime check or
// wire-shape invariant (the metadata, rationale and sanctioned forms live in
// `Rules.fs`):
//
//   * TUA001 — container resolution (`GetService` / `GetRequiredService` /
//     `GetServices` / the keyed forms / `RequestServices`) outside service
//     registration. Sanctioned by shape: an occurrence inside the argument of
//     a registration call (`AddSingleton` / `AddScoped` / `AddTransient` /
//     `AddKeyed*` / `TryAdd*` / `AddHostedService`, or the curried
//     `BackgroundUnit.create` / `Hosting.deferredJobs`, whose factories run
//     against the built container exactly as an `AddSingleton` one does), or
//     inside a binding that itself implements
//     `GetService` (a provider delegating to its inner one).
//   * TUA002 — an `HttpClient` constructed without the platform egress
//     handler. Sanctioned by shape: a construction whose arguments name
//     `PlatformHttpClient`.
//   * TUA003 — `Async.RunSynchronously` outside a program entry point.
//     Sanctioned by shape: an occurrence inside an `[<EntryPoint>]` binding.
//   * TUA005 — a `JsonSerializerOptions` constructed without seeding from
//     `PlatformJson` or `FableConverters`. Sanctioned by shape: a construction
//     whose arguments name `PlatformJson` or `FableConverters`, or that sits
//     inside the `FableConverters` or `PlatformJson` module definition.
//
// The untyped tree cannot see types, so each rule matches NAMES. That is the
// trade the remoting analyser already made: no project options, so it runs
// in the editor, on the CLI and over a whole tree in seconds. A name-match
// can over-report (a user type with a `GetService` method of its own), which
// is why the in-repo gate carries a reasoned inventory rather than treating
// every finding as unanswerable.

module ContainmentRules =

    open FSharp.Compiler.Syntax
    open FSharp.Compiler.Text
    open FSharp.Analyzers.SDK

    type Finding = { Code: string; Range: range }

    let private resolutionNames =
        set [
            "GetService"
            "GetRequiredService"
            "GetServices"
            "GetKeyedService"
            "GetRequiredKeyedService"
            "GetKeyedServices"
            "RequestServices"
        ]

    let private providerImplNames =
        set [
            "GetService"
            "GetRequiredService"
            "GetKeyedService"
            "GetRequiredKeyedService"
        ]

    let private registrationPrefixes = [
        "AddSingleton"
        "AddScoped"
        "AddTransient"
        "AddKeyed"
        "TryAdd"
        "AddHostedService"
    ]

    /// Curried factories whose arguments are registration factories: the
    /// qualifier and the function, matched as the last two names applied.
    let private curriedRegistrations =
        set [ "BackgroundUnit", "create"; "Hosting", "deferredJobs" ]

    /// The function at the head of a curried application —
    /// `BackgroundUnit.create "x" SharedWork (fun sp -> …)` yields
    /// `BackgroundUnit.create` from every nested application.
    let rec private applicationHead (expr: SynExpr) : SynExpr =
        match expr with
        | SynExpr.App(funcExpr = f) -> applicationHead f
        | _ -> expr

    let private isRegistrationCall (name: string) =
        registrationPrefixes
        |> List.exists (fun p -> name.StartsWith(p, System.StringComparison.Ordinal))

    let private idsOf (expr: SynExpr) : Ident list =
        match expr with
        | SynExpr.Ident id -> [ id ]
        | SynExpr.LongIdent(longDotId = SynLongIdent(id = ids)) -> ids
        | SynExpr.DotGet(longDotId = SynLongIdent(id = ids)) -> ids
        | _ -> []

    /// The last name a function expression applies — `services.AddSingleton<T>`
    /// yields `AddSingleton` through the type application.
    let rec private appliedName (expr: SynExpr) : string option =
        match expr with
        | SynExpr.TypeApp(expr = inner) -> appliedName inner
        | _ ->
            match idsOf expr with
            | [] -> None
            | ids -> Some (List.last ids).idText

    let private isAsyncRunSynchronously (ids: Ident list) =
        ids
        |> List.pairwise
        |> List.exists (fun (a, b) -> a.idText = "Async" && b.idText = "RunSynchronously")

    let private isHttpClientType (ids: Ident list) =
        match ids with
        | [] -> false
        | _ -> (List.last ids).idText = "HttpClient"

    let private isJsonSerializerOptionsType (ids: Ident list) =
        match ids with
        | [] -> false
        | _ -> (List.last ids).idText = "JsonSerializerOptions"

    let private isSanctionedJsonProvider (name: string) =
        name = "PlatformJson" || name = "FableConverters"

    let private jsonProviderDefinitionRanges (input: ParsedInput) : ResizeArray<range> =
        let ranges = ResizeArray<range>()

        let rec walkDecls (decls: SynModuleDecl list) =
            for decl in decls do
                match decl with
                | SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = ids); decls = nested; range = r) ->
                    match ids with
                    | _ :: _ when isSanctionedJsonProvider (List.last ids).idText -> ranges.Add r
                    | _ -> ()

                    walkDecls nested
                | _ -> ()

        match input with
        | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules)) ->
            for SynModuleOrNamespace(longId = ids; decls = decls; range = r) in modules do
                match ids with
                | _ :: _ when isSanctionedJsonProvider (List.last ids).idText -> ranges.Add r
                | _ -> ()

                walkDecls decls
        | ParsedInput.SigFile _ -> ()

        ranges

    let private attributeNames (attrs: SynAttributes) =
        attrs
        |> List.collect _.Attributes
        |> List.choose (fun a ->
            match a.TypeName with
            | SynLongIdent(id = []) -> None
            | SynLongIdent(id = ids) -> Some (List.last ids).idText)

    let private bindingName (pat: SynPat) =
        match pat with
        | SynPat.LongIdent(longDotId = SynLongIdent(id = ids)) when not ids.IsEmpty -> Some (List.last ids).idText
        | SynPat.Named(ident = SynIdent(id, _)) -> Some id.idText
        | _ -> None

    type private Collector() =
        inherit ASTCollecting.SyntaxCollectorBase()

        member val Resolutions = ResizeArray<range>()
        member val HttpClientConstructions = ResizeArray<range * range>()
        member val JsonOptionsConstructions = ResizeArray<range * range>()
        member val RunSynchronously = ResizeArray<range>()
        member val PlatformHttpClientMentions = ResizeArray<range>()
        member val SanctionedJsonMentions = ResizeArray<range>()
        member val RegistrationArguments = ResizeArray<range>()
        member val ProviderImplementations = ResizeArray<range>()
        member val EntryPoints = ResizeArray<range>()

        override this.WalkBinding(_, binding) =
            let (SynBinding(attributes = attrs; headPat = pat)) = binding
            let range = binding.RangeOfBindingWithRhs

            match bindingName pat with
            | Some name when providerImplNames.Contains name -> this.ProviderImplementations.Add range
            | _ -> ()

            let names = attributeNames attrs

            if names |> List.exists (fun n -> n = "EntryPoint" || n = "EntryPointAttribute") then
                this.EntryPoints.Add range

        override this.WalkExpr(_, expr) =
            let ids = idsOf expr

            if ids |> List.exists (fun i -> resolutionNames.Contains i.idText) then
                this.Resolutions.Add expr.Range

            if isAsyncRunSynchronously ids then
                this.RunSynchronously.Add expr.Range

            if ids |> List.exists (fun i -> i.idText = "PlatformHttpClient") then
                this.PlatformHttpClientMentions.Add expr.Range

            if ids |> List.exists (fun i -> isSanctionedJsonProvider i.idText) then
                this.SanctionedJsonMentions.Add expr.Range

            match expr with
            | SynExpr.New(targetType = SynType.LongIdent(SynLongIdent(id = typeIds)); expr = args; range = r) when
                isHttpClientType typeIds
                ->
                this.HttpClientConstructions.Add(r, args.Range)
            | SynExpr.New(targetType = SynType.LongIdent(SynLongIdent(id = typeIds)); expr = args; range = r) when
                isJsonSerializerOptionsType typeIds
                ->
                this.JsonOptionsConstructions.Add(r, args.Range)
            | SynExpr.App(funcExpr = f; argExpr = args; range = r) ->
                let curried =
                    match List.rev (idsOf (applicationHead f)) with
                    | name :: qualifier :: _ -> curriedRegistrations.Contains(qualifier.idText, name.idText)
                    | _ -> false

                if curried then
                    this.RegistrationArguments.Add args.Range

                match appliedName f with
                | Some name when isRegistrationCall name -> this.RegistrationArguments.Add args.Range
                | Some "HttpClient" when isHttpClientType (idsOf f) -> this.HttpClientConstructions.Add(r, args.Range)
                | Some "JsonSerializerOptions" when isJsonSerializerOptionsType (idsOf f) ->
                    this.JsonOptionsConstructions.Add(r, args.Range)
                | _ -> ()
            | _ -> ()

    let private within (outers: ResizeArray<range>) (inner: range) =
        outers |> Seq.exists (fun outer -> Range.rangeContainsRange outer inner)

    /// Every TUA finding in one parsed file, in source order.
    let analyze (input: ParsedInput) : Finding list =
        let c = Collector()
        ASTCollecting.walkAst c input

        let tua001 =
            c.Resolutions
            |> Seq.filter (fun r -> not (within c.RegistrationArguments r || within c.ProviderImplementations r))
            |> Seq.map (fun r -> { Code = "TUA001"; Range = r })

        let tua002 =
            c.HttpClientConstructions
            |> Seq.filter (fun (_, args) ->
                not (c.PlatformHttpClientMentions |> Seq.exists (Range.rangeContainsRange args)))
            |> Seq.map (fun (r, _) -> { Code = "TUA002"; Range = r })

        let tua003 =
            c.RunSynchronously
            |> Seq.filter (fun r -> not (within c.EntryPoints r))
            |> Seq.map (fun r -> { Code = "TUA003"; Range = r })

        let jsonProviderDefs = jsonProviderDefinitionRanges input

        let tua005 =
            c.JsonOptionsConstructions
            |> Seq.filter (fun (r, args) ->
                not (within jsonProviderDefs r)
                && not (c.SanctionedJsonMentions |> Seq.exists (Range.rangeContainsRange args)))
            |> Seq.map (fun (r, _) -> { Code = "TUA005"; Range = r })

        Seq.concat [ tua001; tua002; tua003; tua005 ]
        |> Seq.sortBy (fun f -> f.Range.StartLine, f.Range.StartColumn, f.Code)
        |> List.ofSeq

    let toMessage (finding: Finding) : Message = {
        Type = "ToolUp.Analyzers.Containment"
        Message = Rules.message finding.Code
        Code = finding.Code
        Severity = Severity.Warning
        Range = finding.Range
        Fixes = []
    }