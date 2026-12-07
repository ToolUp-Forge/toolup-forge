// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.ResultCapTests

open System.Data
open System.Text
open Expecto
open ToolUp.DataSources.Common
open ToolUp.DataSources.Sql
open ToolUp.Platform
open DataManagementTypes

let private reader (rows: int) =
    let table = new DataTable()
    table.Columns.Add("id", typeof<int64>) |> ignore
    table.Columns.Add("label", typeof<string>) |> ignore

    for i in 1..rows do
        table.Rows.Add(int64 i, "row-" + string i) |> ignore

    table.CreateDataReader()

let private drain cap rows =
    use r = reader rows
    Csv.ofReaderWithin cap r |> Async.RunSynchronously

let tests =
    testList "Result cap (forge#1290)" [
        testCase "a result set within the cap drains whole"
        <| fun () ->
            let bytes = drain { MaxRows = 3L; MaxBytes = 1000L } 3
            Expect.equal (Encoding.UTF8.GetString(bytes).Split('\n').Length) 5 "header, three rows, trailing newline"

        testCase "a result set past the row cap is refused, never truncated"
        <| fun () ->
            Expect.throwsT<ResultCapExceeded>
                (fun () -> drain { MaxRows = 2L; MaxBytes = 1000000L } 3 |> ignore)
                "row cap"

        testCase "a result set past the byte cap is refused"
        <| fun () ->
            Expect.throwsT<ResultCapExceeded>
                (fun () -> drain { MaxRows = 1000L; MaxBytes = 20L } 3 |> ignore)
                "byte cap"

        testCase "classify reports the refusal as a SchemaMismatch naming the limit"
        <| fun () ->
            match Errors.classify "ctx" (ResultCapExceeded(ResultCapLimit.Rows, 2L)) with
            | SchemaMismatch message -> Expect.stringContains message "2 rows" "names the maximum"
            | other -> failtestf "expected SchemaMismatch, got %A" other

        testCase "the default cap is positive and the timeout clamp holds a tenant value to the ceiling"
        <| fun () ->
            Expect.isGreaterThan ResultCap.defaults.MaxRows 0L "rows"
            Expect.equal (SqlDataSource.clampCommandTimeout 1) 1 "below the ceiling is kept"

            Expect.equal
                (SqlDataSource.clampCommandTimeout System.Int32.MaxValue)
                SqlDataSource.DefaultMaxCommandTimeoutSeconds
                "above the ceiling is clamped"
    ]