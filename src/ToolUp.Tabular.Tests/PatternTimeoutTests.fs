// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Tabular.Tests.PatternTimeoutTests

open System.Diagnostics
open Expecto
open ToolUp.Tabular
open ToolUp.Tabular.Tests.Fixtures

let private schema =
    TableSchema.make [
        ColumnSchema.make "Code" ColumnType.Text
        |> ColumnSchema.withConstraints {
            ColumnConstraints.none with
                Pattern = Some "(a+)+"
        }
    ]

let private read text =
    use stream = csvStream text
    TabularReader.readCsv schema CsvReadOptions.defaults stream

let tests =
    testList "Pattern timeout (forge#1290)" [
        testCase "a catastrophic-backtracking cell is a validation failure for that cell, not a hang"
        <| fun () ->
            let hostile = String.replicate 60 "a" + "!"
            let watch = Stopwatch.StartNew()
            let result = read ("Code\n" + hostile + "\naaa\naa\n")
            watch.Stop()

            Expect.isLessThan watch.Elapsed.TotalSeconds 30.0 "the match was cut off"
            Expect.equal result.Rows.Length 2 "the other rows still bind"

            let kinds = result.CellErrors |> List.map _.Violation

            Expect.equal
                kinds
                [ Some(ConstraintViolation.PatternMismatch "(a+)+") ]
                "the hostile cell failed as a pattern mismatch"

        testCase "an ordinary pattern still matches"
        <| fun () ->
            let result = read "Code\naaa\n"
            Expect.equal result.Rows.Length 1 "bound"
            Expect.isEmpty result.CellErrors "no error"
    ]