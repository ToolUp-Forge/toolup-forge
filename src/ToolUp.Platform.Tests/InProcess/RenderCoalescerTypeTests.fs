module ToolUp.Platform.Tests.InProcess.RenderCoalescerTypeTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.PublicRendering

// ─── The default coalescer, one key at two result types ─────────────
//
// `Coalesce<'T>` is generic and its in-flight map is not, so the result
// type has to be part of what an entry is filed under. The calls in each
// case overlap: a finished round frees its key, so two calls one after the
// other never meet and would prove nothing.

let private key: RenderKey = {
    Slug = "about"
    ScopeId = "public"
    ContentVersion = ""
}

let private finish (work: Task<'T>) : 'T =
    work.WaitAsync(TimeSpan.FromSeconds 10.0).GetAwaiter().GetResult()

/// A producer that counts its runs and holds its result until `gate` opens.
let private gated (runs: int ref) (gate: TaskCompletionSource<unit>) (result: 'T) () : Async<'T> = async {
    Interlocked.Increment(&runs.contents) |> ignore
    do! Async.AwaitTask gate.Task
    return result
}

let tests =
    testList "InProcessRenderCoalescer — one key, two result types" [

        testCase "overlapping calls at two types each get their own result"
        <| fun _ ->
            let coalescer = InProcessRenderCoalescer.create ()
            let gate = TaskCompletionSource<unit>()
            let textRuns, numberRuns = ref 0, ref 0

            let text = coalescer.Coalesce key (gated textRuns gate "body") |> Async.StartAsTask

            let number = coalescer.Coalesce key (gated numberRuns gate 42) |> Async.StartAsTask

            gate.SetResult()

            Expect.equal (finish text) "body" "the string caller gets the string its producer made"
            Expect.equal (finish number) 42 "the int caller gets the int its producer made"
            Expect.equal textRuns.Value 1 "the string producer ran once"
            Expect.equal numberRuns.Value 1 "the int producer ran once, under its own entry"

        testCase "a round that ends at one type leaves the other type's round in flight"
        <| fun _ ->
            let coalescer = InProcessRenderCoalescer.create ()
            let textGate = TaskCompletionSource<unit>()
            let numberGate = TaskCompletionSource<unit>()
            let textRuns, numberRuns = ref 0, ref 0

            let text =
                coalescer.Coalesce key (gated textRuns textGate "body") |> Async.StartAsTask

            let first =
                coalescer.Coalesce key (gated numberRuns numberGate 1) |> Async.StartAsTask

            textGate.SetResult()
            Expect.equal (finish text) "body" "the string round ends first"

            let second =
                coalescer.Coalesce key (gated numberRuns numberGate 2) |> Async.StartAsTask

            numberGate.SetResult()

            Expect.equal (finish first) 1 "the int round's first caller gets its result"
            Expect.equal (finish second) 1 "a later int caller joined the round still in flight"
            Expect.equal numberRuns.Value 1 "the int producer ran once across both callers"

        testCase "a round that has ended is released at its own type"
        <| fun _ ->
            let coalescer = InProcessRenderCoalescer.create ()
            let gate = TaskCompletionSource<unit>()
            gate.SetResult()
            let runs = ref 0

            let call (result: int) =
                coalescer.Coalesce key (gated runs gate result) |> Async.StartAsTask |> finish

            Expect.equal (call 1) 1 "the first round's result"
            Expect.equal (call 2) 2 "the next call runs its own producer"
            Expect.equal runs.Value 2 "each round ran once"
    ]