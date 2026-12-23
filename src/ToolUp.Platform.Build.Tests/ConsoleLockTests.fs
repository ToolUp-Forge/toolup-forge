// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The pinned Expecto survives a stdout writer racing a stderr writer.
///
/// Off Windows, .NET takes `lock (Console.Out)` inside every raw console write.
/// Expecto before 11.1.1 took its own buffer lock first when the write came
/// from `Console.Error`, and second when it came from `Console.Out`, so a
/// logger's thread printing beside a test's `eprintfn` could hang a pack for
/// good, sequenced or not (haf/expecto#519). The race runs in a child process:
/// a deadlocked writer cannot be stopped from inside its own.
///
/// On Windows the raw write takes no such lock, so this passes under any
/// Expecto there; the Linux run is the one that holds the pin.
module ToolUp.Platform.Build.Tests.ConsoleLockTests

open System
open System.Diagnostics
open System.Reflection
open System.Threading
open Expecto

/// The argument that makes this pack's executable run the race and nothing else.
[<Literal>]
let ChildArgument = "--console-lock-race"

[<Literal>]
let private LinesPerWriter = 5000

/// The race, under Expecto's runner because the runner installs the writers.
let runRace () : int =
    let race =
        testCase "race" (fun () ->
            use start = new Barrier 2

            let writer (write: string -> unit) =
                let thread =
                    Thread(fun () ->
                        start.SignalAndWait()

                        for _ in 1..LinesPerWriter do
                            write "x")

                thread.IsBackground <- true
                thread.Start()
                thread

            // Read inside the case: the runner has replaced both by now.
            let threads = [ writer Console.Out.WriteLine; writer Console.Error.WriteLine ]

            for thread in threads do
                thread.Join())

    runTestsWithCLIArgs [ CLIArguments.Sequenced ] [||] race

let tests =
    testList "the console under Expecto" [
        testCase "a stdout writer and a stderr writer both finish" (fun () ->
            let info = ProcessStartInfo "dotnet"
            info.ArgumentList.Add(Assembly.GetExecutingAssembly().Location)
            info.ArgumentList.Add ChildArgument
            info.RedirectStandardOutput <- true
            info.RedirectStandardError <- true
            info.UseShellExecute <- false

            use child = Process.Start info
            let output = child.StandardOutput.ReadToEndAsync()
            let errors = child.StandardError.ReadToEndAsync()

            if not (child.WaitForExit(TimeSpan.FromSeconds 60.0)) then
                child.Kill true
                child.WaitForExit()

                failtestf
                    "the two writers deadlocked: still running after 60 s, %d characters printed"
                    output.Result.Length

            Expect.equal child.ExitCode 0 (sprintf "the race ran and passed: %s" errors.Result)

            Expect.isGreaterThanOrEqual
                (output.Result.Split('x').Length - 1)
                (2 * LinesPerWriter)
                "both writers printed every line")
    ]