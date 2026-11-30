// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Waiting on a mounted React tree: a mounted case polls the tree for the
/// state it is about instead of reading it after a fixed delay, so a loaded
/// machine makes the case slower, never red.
module ToolUp.AI.Client.Tests.MountedTree

open Fable.Core
open ToolUp.AI.Client.Tests.NodeTest

/// How often a mounted case looks at the tree, and how long it waits for
/// the tree to reach the state it is about before it fails.
[<Literal>]
let PollMs = 10

[<Literal>]
let DeadlineMs = 20000

[<Emit("$0.querySelector($1)")>]
let query (host: obj) (selector: string) : obj = jsNative

[<Emit("$0.textContent")>]
let textOf (el: obj) : string = jsNative

/// When the tree has reached the state a mounted case is about.
type Ready =
    /// The selector matches an element: the element a click goes to, or
    /// the element the case reads.
    | Shows of selector: string
    /// The host's text contains the phrase.
    | Says of phrase: string

let isReady (host: obj) (ready: Ready) =
    match ready with
    | Shows selector -> not (isNull (query host selector))
    | Says phrase -> (textOf host).Contains phrase

/// Poll `host` every `PollMs` until it is `ready`, then call `next` with
/// `Ok ()`; a tree that is not ready by `DeadlineMs` calls it with the
/// error, naming the text the tree did render.
let waitFor (host: obj) (ready: Ready) (next: Result<unit, string> -> unit) : unit =
    let rec poll waited =
        if isReady host ready then
            next (Ok())
        elif waited >= DeadlineMs then
            next (Error(sprintf "the tree was not ready (%A) after %d ms; it read: %s" ready waited (textOf host)))
        else
            JS.setTimeout (fun () -> poll (waited + PollMs)) PollMs |> ignore

    poll 0

/// A mounted case: `run` mounts and hands its report to the callback; the
/// case ends when the report arrives, and `check` asserts on it.
let testMounted (name: string) (run: (Result<'run, string> -> unit) -> unit) (check: 'run -> unit) : TestItem =
    testCaseWhenDone name (fun finished ->
        run (fun outcome ->
            match outcome with
            | Error reason -> finished (Some(exn reason))
            | Ok r ->
                try
                    check r
                    finished None
                with ex ->
                    finished (Some ex)))