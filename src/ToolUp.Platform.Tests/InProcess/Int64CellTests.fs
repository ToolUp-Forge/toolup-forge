// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.Int64CellTests

// ─── A 64-bit integer cell is carried exactly ────────────────────────
//
// The kernel's columns hold a 64-bit integer as its own cell. Every read of
// such a cell here is the integer it holds or a refusal naming its column:
// the first integer a float cannot hold (2^53 + 1) and both ends of the
// range show a conversion through one, and a null shows an absent value is
// still absent.

open System
open Expecto
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Facts
open ToolUp.Facts.Presentation

/// 2^53 + 1, the two ends of the range, and no value.
let internal values: int64 option list = [ Some 9007199254740993L; Some Int64.MinValue; Some Int64.MaxValue; None ]

let private cellOf (value: int64 option) : Cell =
    value |> Option.map Int64 |> Option.defaultValue Null

let private table (columns: (string * ColumnType * Cell list) list) : Table =
    let built =
        columns
        |> List.map (fun (name, ty, cells) ->
            match Column.ofCells name ty cells with
            | Ok c -> Field.create name ty, c
            | Error e -> failtestf "column '%s': %s" name (ColumnCodec.errorString e))

    {
        Schema = List.map fst built
        Columns = List.map snd built
    }

let private encoded (t: Table) : string =
    match FactBrowseSlice.encode t with
    | Ok text -> text
    | Error e -> failtest e

let private day (n: int) =
    DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(float n)

/// One head per value, in order: the metric's own column is decimal, so the
/// slice's other columns are the shipped layout.
let private sliceTable (count: int) : Table =
    let heads: FactSliceCell list = [
        for i in 0 .. count - 1 ->
            {
                Metric = "units"
                FactId = sprintf "f%d" i
                Subject = sprintf "sites/s%d" i
                SubjectPath = [ sprintf "s%d" i ]
                PeriodFrom = day 0
                PeriodTo = day 1
                PeriodLabel = None
                Value = Some 1m
                Rendering = Some "1"
                AsOf = day 2
                Freshness = "fresh"
                WithheldPolicy = None
                RankDescending = Some(i + 1)
                RankAscending = Some(count - i)
            }
    ]

    match FactBrowseSlice.build [ "units" ] heads with
    | Ok t -> t
    | Error e -> failtest e

/// `t` with the column `name` holding `cells`, 64-bit integers.
let private withInt64 (name: string) (cells: Cell list) (t: Table) : Table =
    let replacement = table [ name, Int64Type, cells ]

    {
        Schema =
            t.Schema
            |> List.map (fun f -> if f.Name = name then replacement.Schema.Head else f)
        Columns =
            t.Columns
            |> List.map (fun c -> if c.Name = name then replacement.Columns.Head else c)
    }

let private sliceOf (t: Table) : FactSlice = {
    TableId = "trade"
    Hierarchy = "sites"
    Level = "site"
    Method = "m"
    PeriodFrom = day 0
    PeriodTo = day 1
    SubjectPrefix = []
    Metrics = [
        {
            Metric = "units"
            DisplayFormat = ""
            RollUp = FactRollUp.Undeclared
        }
    ]
    Table = encoded t
    RunStamp = None
    CellCount = Table.rowCount t
    MaxCells = 1000
    RankCeiling = 1000
    WithheldCount = 0
    Withheld = []
}

let private held (t: Table) : FactBrowseSlice.Held =
    match FactBrowseSlice.hold (sliceOf t) with
    | Ok h -> h
    | Error e -> failtest e

let private seriesQuery: FactSeriesQuery = {
    TableId = "trade"
    Metric = "units"
    SubjectPrefix = []
    SubjectLevel = None
    PeriodFrom = day 0
    PeriodTo = day 1
    MaxPoints = 100
    View = None
    Grain = None
}

let private figures = values |> List.map (Option.map decimal)

let tests =
    testList "A 64-bit integer cell is carried exactly" [
        test "the grid's text is the integer's digits, and empty for a null" {
            Expect.equal
                (values |> List.map (cellOf >> PipelineBlock.cellText))
                [ "9007199254740993"; "-9223372036854775808"; "9223372036854775807"; "" ]
                "every digit"
        }

        test "a slice's 64-bit column profiles as numeric, its null as missing" {
            let slice = sliceTable 4 |> withInt64 "units" (values |> List.map cellOf) |> sliceOf

            match MethodTool.profileOf slice with
            | Error e -> failtest e
            | Ok profile ->
                let column = profile.Columns |> List.find (fun c -> c.Name = "units")
                Expect.equal column.Level Fuaran.MethodCards.Level.Numeric "a number"
                Expect.equal column.MissingPercent 25 "one of four is null"
        }

        test "a view's series draws the integers, and a null as a point with no value" {
            let t = sliceTable 4 |> withInt64 "units" (values |> List.map cellOf)

            let result: ViewResult = {
                View = "v"
                Version = "1"
                PipelineHash = ""
                ModelHash = ""
                Result = {
                    Request = {
                        TableId = "trade"
                        PeriodFrom = day 0
                        PeriodTo = day 1
                        PathPrefix = []
                        Metrics = []
                        Pipeline = "[]"
                    }
                    Table = encoded t
                    Rows = 4
                    Columns = t.Schema |> List.map _.Name
                    Withheld = []
                    PipelineHash = ""
                    RunStamp = None
                    ReadAt = day 2
                    SliceCells = 4
                    FactIds = []
                    FactIdCount = 0
                }
            }

            match ViewRegistry.seriesOf seriesQuery "" result with
            | Error e -> failtest e
            | Ok series -> Expect.equal (series.Points |> List.map _.Value) figures "the integers, exactly"
        }

        test "a local series read of a 64-bit column draws the integers" {
            let h = sliceTable 4 |> withInt64 "units" (values |> List.map cellOf) |> held

            match FactBrowseSlice.series h seriesQuery with
            | Error e -> failtest e
            | Ok series -> Expect.equal (series.Points |> List.map _.Value) figures "the integers, exactly"
        }
    ]