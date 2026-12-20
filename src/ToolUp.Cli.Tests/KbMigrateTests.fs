// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// `toolup kb migrate`: the verb's own surface (what it forwards to the
/// composition root, how it refuses credential flags, and how it reports) and
/// the `kb-migrate` operator-task startup mode.
module ToolUp.Cli.Tests.KbMigrateTests

open System
open System.IO
open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Cli
open ToolUp.Platform.Compose
open ToolUp.KnowledgeStores.Postgres.KnowledgeStoreMigration

let private parsed (args: string list) =
    match KbMigrateCommand.parse args with
    | Ok opts -> opts
    | Error e -> failtestf "expected %A to parse, got: %s" args e

let private fakeRunner (report: string option) (code: int option) (seen: ResizeArray<string * string list>) =
    fun (fileName: string) (args: string list) (_: int) ->
        seen.Add((fileName, args))

        match report, args |> List.skipWhile ((<>) "--operator-task-out") with
        | Some text, _ :: path :: _ -> File.WriteAllText(path, text)
        | _ -> ()

        code

let private verbTests =
    testList "the verb" [
        testCase "task arguments are forwarded verbatim; root flags belong to the verb" (fun _ ->
            let opts =
                parsed [ "--dll"; "app/App.dll"; "--scope"; "team-a"; "--timeout"; "120"; "--dry-run" ]

            Expect.equal opts.Root (Choice2Of2 "app/App.dll") "the built root"
            Expect.equal opts.TimeoutSeconds 120 "the timeout"
            Expect.equal opts.TaskArgs [ "--scope"; "team-a"; "--dry-run" ] "forwarded args"

            let fileName, args = KbMigrateCommand.invocation opts "out.txt"
            Expect.equal fileName "dotnet" "runs dotnet"

            Expect.equal
                args
                [
                    "app/App.dll"
                    "--operator-task-out"
                    "out.txt"
                    "--operator-task"
                    "kb-migrate"
                    "--scope"
                    "team-a"
                    "--dry-run"
                ]
                "operator-task startup mode with kb-migrate")

        testCase "default root is current project without a launch profile" (fun _ ->
            let _, args = KbMigrateCommand.invocation (parsed [ "--all-scopes" ]) "o"

            Expect.equal
                args
                [
                    "run"
                    "--project"
                    "."
                    "--no-launch-profile"
                    "--"
                    "--operator-task-out"
                    "o"
                    "--operator-task"
                    "kb-migrate"
                    "--all-scopes"
                ]
                "dotnet run --project .")

        testCase "usage errors and credential flags are refused before starting any process" (fun _ ->
            Expect.isError (KbMigrateCommand.parse [ "--dry-run" ]) "no scope"
            Expect.isError (KbMigrateCommand.parse [ "--all-scopes"; "--project"; "a"; "--dll"; "b" ]) "two roots"
            Expect.isError (KbMigrateCommand.parse [ "--all-scopes"; "--timeout"; "0" ]) "zero timeout"
            Expect.isError (KbMigrateCommand.parse [ "--all-scopes"; "--dll" ]) "missing flag value"

            for forbidden in
                [
                    "--connection"
                    "--connection-string"
                    "--password"
                    "--secret"
                    "--storage-connection"
                ] do
                Expect.isError
                    (KbMigrateCommand.parse [ "--scope"; "team-a"; forbidden; "Host=127.0.0.1" ])
                    (sprintf "must refuse %s" forbidden)

            let code =
                Dispatch.run [ KbMigrateCommand.command ] [| "kb"; "migrate"; "--dry-run" |]

            Expect.equal code Dispatch.ExitUsage "exit 2")

        testCase "help text offers no connection string or credential flags" (fun _ ->
            let text = String.concat "\n" KbMigrateCommand.help

            for flag in [ "--connection"; "--connection-string"; "--password"; "--secret" ] do
                Expect.isFalse (text.Contains flag) (sprintf "help must not offer %s" flag))

        testCase "report is printed, exit code returned, and temp report file deleted" (fun _ ->
            let seen = ResizeArray()
            use out = new StringWriter()

            let code =
                KbMigrateCommand.run
                    (fakeRunner (Some "team-a: VERIFICATION FAILED\n  chunk doc-1:chunk:0 tampered\n") (Some 1) seen)
                    out
                    (parsed [ "--scope"; "team-a" ])

            Expect.equal code 1 "task exit code"
            Expect.stringContains (out.ToString()) "doc-1:chunk:0 tampered" "report printed"
            let _, args = seen[0]
            let file = args |> List.skipWhile ((<>) "--operator-task-out") |> List.item 1
            Expect.isFalse (File.Exists file) "temp file cleaned up")

        testCase "missing report or timeout fails rather than reading green" (fun _ ->
            use out = new StringWriter()
            let opts = parsed [ "--scope"; "team-a" ]

            Expect.equal
                (KbMigrateCommand.run (fakeRunner None (Some 0) (ResizeArray())) out opts)
                Dispatch.ExitRuntimeError
                "exit 0 without report is runtime error"

            Expect.equal
                (KbMigrateCommand.run (fakeRunner None None (ResizeArray())) out opts)
                Dispatch.ExitRuntimeError
                "timeout is runtime error"

            Expect.equal (out.ToString()) "" "no report printed")
    ]

let private startupModeTests =
    testList "startup mode" [
        testCase "--operator-task kb-migrate selects RunOperatorTask and forwards task args" (fun _ ->
            let argv = [
                "app.dll"
                "--operator-task-out"
                "o.txt"
                "--operator-task"
                KbMigrateTask.Name
                "--scope"
                "team-a"
                "--dry-run"
            ]

            Expect.equal (StartupModes.detect argv) StartupModes.RunOperatorTask "mode"

            Expect.equal
                (StartupModes.operatorTask argv)
                (Some("kb-migrate", [ "--scope"; "team-a"; "--dry-run" ]))
                "task name and args"

            Expect.equal (StartupModes.operatorTaskOut argv) (Some "o.txt") "out path")

        testCase "withKbMigrateTask registers kb-migrate on ServerApp" (fun _ ->
            let app = ServerApp.empty |> KnowledgeStoreMigrationCompose.withKbMigrateTask
            let services = ServiceCollection() :> IServiceCollection

            let registered =
                match ServerApp.serviceConfig app with
                | Some register -> register services
                | None -> services

            use provider = registered.BuildServiceProvider()

            let names =
                provider.GetServices<StartupModes.OperatorTask>()
                |> Seq.map _.Name
                |> List.ofSeq

            Expect.equal names [ KbMigrateCommand.TaskName ] "verb TaskName matches operator task name")
    ]

[<Tests>]
let tests = testList "toolup kb migrate" [ verbTests; startupModeTests ]