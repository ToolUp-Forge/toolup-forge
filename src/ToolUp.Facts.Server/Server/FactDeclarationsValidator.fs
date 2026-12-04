// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Compose

// ─── What a deployment declared and left undescribed ─────────────────
//
// A description is optional (GP 11): a metric's `Context`, a fact table's
// description and a subject's description each default to nothing, and an
// optional field nobody is told about stays empty. The assistant's
// discovery tools then report names and units only. This audit names every
// declaration that carries no description, grouped by declaring module,
// with the one registration call each needs.
//
// It is information, never a refusal. The preflight result type has no
// informational severity (`Ok | Warning | Error`), and a `Warning` would
// move every deployment that has not described itself to `Warned` on its
// readiness report, which is a runtime-visible change for a field that is
// optional by design. So the finding is logged at Info and the validator
// answers `Ok`.

/// The declarations one module left undescribed, by kind.
type UndescribedDeclarations = {
    /// The declaring module; `FactDeclarationsAudit.Unattributed` when the
    /// composed registry does not record it.
    ModuleName: string
    /// Metric ids registered without a `Context`.
    Metrics: string list
    /// Fact table ids declared without a description.
    Tables: string list
    /// Subject ids declared without a description.
    Subjects: string list
}

[<RequireQualifiedAccess>]
module FactDeclarationsAudit =

    /// The group a declaration falls under when its registry does not
    /// record the declaring module (an externally supplied registry).
    [<Literal>]
    let Unattributed = "(module not recorded)"

    /// Stable `IConfigValidator.Name` of the audit.
    [<Literal>]
    let ValidatorName = "fact-declarations-described"

    type private Kind =
        | Metric
        | Table
        | Subject

    let private isBlank (text: string) : bool = String.IsNullOrWhiteSpace text

    let private metricGaps (registry: IMetricRegistry) : (string * Kind * string) list =
        let undescribed (definition: MetricDefinition) =
            match definition.Context with
            | Some context -> isBlank context
            | None -> true

        match MetricRegistry.tryRegistrations registry with
        | Some(registrations, _) -> [
            for r in registrations do
                if undescribed r.Definition then
                    r.Module, Metric, r.Definition.Id
          ]
        | None -> [
            for definition in registry.Metrics do
                if undescribed definition then
                    Unattributed, Metric, definition.Id
          ]

    let private subjectGaps (registry: IMetricRegistry) : (string * Kind * string) list =
        let undescribed (subjectId: string) =
            match MetricRegistry.trySubjectDescription registry subjectId with
            | Some description -> isBlank description.Description
            | None -> true

        match MetricRegistry.tryRegistrations registry with
        | Some(_, registrations) -> [
            for r in registrations do
                if undescribed r.Definition.Id then
                    r.Module, Subject, r.Definition.Id
          ]
        | None -> [
            for definition in registry.Subjects do
                if undescribed definition.Id then
                    Unattributed, Subject, definition.Id
          ]

    let private tableGaps (registry: IFactTableRegistry) : (string * Kind * string) list = [
        for table in registry.Tables do
            let undescribed =
                match FactTableRegistry.tryDescription registry table.Id with
                | Some description -> isBlank description.Description
                | None -> true

            if undescribed then
                registry.DeclaringModule table.Id |> Option.defaultValue Unattributed, Table, table.Id
    ]

    /// Every undescribed metric, table and subject the two registries hold,
    /// grouped by declaring module in the order the modules first appear.
    /// A deployment with everything described answers the empty list.
    let undescribed
        (metrics: IMetricRegistry option)
        (tables: IFactTableRegistry option)
        : UndescribedDeclarations list =
        let gaps = [
            yield! metrics |> Option.map metricGaps |> Option.defaultValue []
            yield! tables |> Option.map tableGaps |> Option.defaultValue []
            yield! metrics |> Option.map subjectGaps |> Option.defaultValue []
        ]

        gaps
        |> List.map (fun (moduleName, _, _) -> moduleName)
        |> List.distinct
        |> List.map (fun moduleName ->
            let ids kind =
                gaps
                |> List.choose (fun (m, k, id) -> if m = moduleName && k = kind then Some id else None)
                |> List.distinct

            {
                ModuleName = moduleName
                Metrics = ids Metric
                Tables = ids Table
                Subjects = ids Subject
            })

    let private quoted (ids: string list) : string =
        ids |> List.map (sprintf "'%s'") |> String.concat ", "

    /// The finding: one message naming each undescribed declaration under
    /// its module, with a count and the remedy for each kind.
    let message (gaps: UndescribedDeclarations list) : string =
        let count =
            gaps
            |> List.sumBy (fun g -> g.Metrics.Length + g.Tables.Length + g.Subjects.Length)

        let perModule =
            gaps
            |> List.map (fun g ->
                let parts = [
                    if not g.Metrics.IsEmpty then
                        sprintf "%d metric(s) without Context: %s" g.Metrics.Length (quoted g.Metrics)
                    if not g.Tables.IsEmpty then
                        sprintf "%d fact table(s) without a description: %s" g.Tables.Length (quoted g.Tables)
                    if not g.Subjects.IsEmpty then
                        sprintf "%d subject(s) without a description: %s" g.Subjects.Length (quoted g.Subjects)
                ]

                sprintf "module '%s' - %s" g.ModuleName (String.concat "; " parts))
            |> String.concat "\n  "

        sprintf
            "%d declaration(s) in %d module(s) carry no description, so the assistant's discovery tools report names and units only.\n  %s\nRemedy, one call each: set Context = Some \"...\" on the metric passed to ServerModule.declareMetrics; ServerModule.describeFactTables for a table; ServerModule.describeSubjects for a subject. Prose about what a thing is, never a figure. A description is optional; this is information only."
            count
            gaps.Length
            perModule

/// Preflight validator that reports what the deployment declared and left
/// undescribed (`FactDeclarationsAudit`). Its finding goes to `report`
/// (the startup logger at Info) and its result is always `Ok`: it can never
/// refuse a start, and a fully described deployment reports nothing.
type FactDeclarationsValidator
    (metrics: unit -> IMetricRegistry option, tables: unit -> IFactTableRegistry option, report: string -> unit) =

    interface ConfigValidation.IConfigValidator with
        member _.Name = FactDeclarationsAudit.ValidatorName
        member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

        member _.Validate() = async {
            match FactDeclarationsAudit.undescribed (metrics ()) (tables ()) with
            | [] -> ()
            | gaps -> report (FactDeclarationsAudit.message gaps)

            return ConfigValidation.ValidationResult.Ok
        }

// ─── A subject level named like another column of its table ──────────
//
// Each subject level a fact table sits under is a column of its slice and
// of its dataset model, named by the level (`FactBrowseSlice.tableLevels`).
// A level whose name another column of the table already takes would read
// as that column, so the declaration is refused at startup, naming the
// table, the level and what it collides with. It is never renamed: a key a
// relation or a view names must mean one thing.

/// A declared fact table one of whose subject levels would name a column its
/// slice already gives another column.
type FactTableLevelCollision = {
    /// The declaring module; `FactDeclarationsAudit.Unattributed` when the
    /// registry does not record it.
    ModuleName: string
    /// The table's id.
    Table: string
    /// The level and what its column collides with.
    Collision: FactSliceLevelCollision
}

[<RequireQualifiedAccess>]
module FactTableLevelColumns =

    /// Stable `IConfigValidator.Name` of the check.
    [<Literal>]
    let ValidatorName = "fact-table-level-columns"

    /// The rule a collision is refused under.
    [<Literal>]
    let CollisionRule = "fact-table-level-column-collision"

    /// The subject levels `table`'s slice and model carry as columns, read off
    /// its hierarchy among `subjects`; none when its hierarchy is not among
    /// them or its level is not one of the hierarchy's.
    let levelsOf (subjects: SubjectDefinition list) (table: FactTableDefinition) : string list =
        subjects
        |> List.tryFind (fun s -> s.Id = table.Hierarchy)
        |> Option.map (fun s -> FactBrowseSlice.tableLevels s.Levels table.Level)
        |> Option.defaultValue []

    /// Every collision among `tables`, in table then level order.
    let collisions
        (subjects: SubjectDefinition list)
        (tables: FactTableRegistration list)
        : FactTableLevelCollision list =
        [
            for r in tables do
                for collision in
                    FactBrowseSlice.levelCollisions
                        (levelsOf subjects r.Definition)
                        (FactTableDefinition.metrics r.Definition) do
                    {
                        ModuleName = r.Module
                        Table = r.Definition.Id
                        Collision = collision
                    }
        ]

    /// One sentence naming the collision and its remedy.
    let describe (c: FactTableLevelCollision) : string =
        sprintf
            "module '%s', fact table '%s': %s. A level's column is named by the level and never renamed; rename the level or the metric."
            c.ModuleName
            c.Table
            (FactBrowseSlice.describeCollision c.Collision)

    /// The startup verdict: `Ok` with no collision, else an `Error` naming each.
    let validationResult (found: FactTableLevelCollision list) : ConfigValidation.ValidationResult =
        match found with
        | [] -> ConfigValidation.ValidationResult.Ok
        | found ->
            found
            |> List.map (fun c -> sprintf "[%s] %s" CollisionRule (describe c))
            |> String.concat "\n"
            |> ConfigValidation.ValidationResult.Error

/// Preflight validator refusing a start whose fact tables carry a subject
/// level named like another of the table's columns (`FactTableLevelColumns`).
/// Structural: an in-memory join over the composed registries, so it runs
/// under `SkipPreflight` too.
type FactTableLevelColumnsValidator(metrics: unit -> IMetricRegistry option, tables: unit -> IFactTableRegistry option)
    =

    interface ConfigValidation.IStructuralClassValidator

    interface ConfigValidation.IConfigValidator with
        member _.Name = FactTableLevelColumns.ValidatorName
        member _.Timeout = ConfigValidation.IConfigValidator.defaultTimeout

        member _.Validate() = async {
            match metrics (), tables () with
            | Some metrics, Some tables ->
                let registrations = [
                    for t in tables.Tables do
                        {
                            FactTableRegistration.Module =
                                tables.DeclaringModule t.Id
                                |> Option.defaultValue FactDeclarationsAudit.Unattributed
                            Definition = t
                        }
                ]

                return
                    FactTableLevelColumns.collisions metrics.Subjects registrations
                    |> FactTableLevelColumns.validationResult
            | _ -> return ConfigValidation.ValidationResult.Ok
        }

module internal FactDeclarationsValidatorRegistration =

    // The last instance registered for `'T`, as a built provider would
    // resolve it. Validators run on the instances registered at compose
    // end, so the audit reads the collection it was registered into.
    let private lastInstance<'T when 'T: not struct> (services: IServiceCollection) : 'T option =
        services
        |> Seq.filter (fun d -> d.ServiceType = typeof<'T> && not d.IsKeyedService)
        |> Seq.tryLast
        |> Option.bind (fun d ->
            match d.ImplementationInstance with
            | :? 'T as instance -> Some instance
            | _ -> None)

    let private present<'V> (services: IServiceCollection) : bool =
        services
        |> Seq.exists (fun d -> not d.IsKeyedService && (d.ImplementationInstance :? 'V))

    /// Add the audit and the level-column check to `services`, each once.
    let register (services: IServiceCollection) : IServiceCollection =
        let services =
            if present<FactDeclarationsValidator> services then
                services
            else
                services.AddSingleton<ConfigValidation.IConfigValidator>(
                    FactDeclarationsValidator(
                        (fun () -> lastInstance<IMetricRegistry> services),
                        (fun () -> lastInstance<IFactTableRegistry> services),
                        (fun message ->
                            lastInstance<ILogger> services
                            |> Option.iter (fun logger -> logger.Info message))
                    )
                    :> ConfigValidation.IConfigValidator
                )

        if present<FactTableLevelColumnsValidator> services then
            services
        else
            services.AddSingleton<ConfigValidation.IConfigValidator>(
                FactTableLevelColumnsValidator(
                    (fun () -> lastInstance<IMetricRegistry> services),
                    (fun () -> lastInstance<IFactTableRegistry> services)
                )
                :> ConfigValidation.IConfigValidator
            )