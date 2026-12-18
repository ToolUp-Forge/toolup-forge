// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The shell's presence mount sends only where the server serves presence.
///
/// Mounted in a real React tree in jsdom, over a transport that counts what
/// it is asked: with the server's answer "served" the heartbeat runs and the
/// departure is sent on unmount; "not served" sends nothing, logs one message
/// per page and gives the hooks what they read with no provider; "not yet
/// known" sends nothing until the answer arrives; and an answer that could not
/// be read runs the heartbeat as before. The views beneath keep their place in
/// the tree when the answer arrives.
module ToolUp.AI.Client.Tests.PresenceMountTests

open Fable.Core
open Fable.Core.JsInterop
open Feliz
open ToolUp.Platform
open ToolUp.AI.Client.Tests.NodeTest
open ToolUp.AI.Client.Tests.RenderScope
open ToolUp.AI.Client.Tests.MountedTree

[<Import("createRoot", from = "react-dom/client")>]
let private createRoot (container: obj) : obj = jsNative

/// Record what the presence mount writes to `console.warn`, returning a
/// function that restores the console and gives the messages.
[<Emit("""(() => {
    const prior = console.warn;
    const seen = [];
    console.warn = (...args) => {
        const text = args.map(String).join(" ");
        if (text.indexOf("[client.presence]") >= 0) { seen.push(text); } else { prior(...args); }
    };
    return () => { console.warn = prior; return seen; };
})()""")>]
let private recordWarnings () : unit -> string array = jsNative

let private peer: PresencePeer = {
    UserId = "someone-else"
    DisplayName = None
    Location = PresenceLocation.ofModule "m1"
    LastSeen = System.DateTime(2026, 1, 1)
}

/// A transport that records each call it is asked to make by name.
let private countingApi (calls: ResizeArray<string>) : IPresenceApi = {
    Heartbeat =
        fun _ -> async {
            calls.Add "Heartbeat"
            return [ peer ]
        }
    Leave = fun () -> async { calls.Add "Leave" }
    Roster =
        fun () -> async {
            calls.Add "Roster"
            return [ peer ]
        }
    AcquireLock = fun _ -> async { return failwith "the mount takes no lock" }
    RenewLock = fun _ -> async { return failwith "the mount takes no lock" }
    ReleaseLock = fun _ -> async { calls.Add "ReleaseLock" }
    LockHolder = fun _ -> async { return None }
}

let private lockRef: EntityLockRef = { EntityType = "Doc"; EntityId = "d1" }

/// A view beneath the mount: counts its own mounts, and shows what the
/// presence hooks read.
[<ReactComponent>]
let private Beneath (mounts: ResizeArray<int>) =
    React.useEffectOnce (fun () -> mounts.Add 1)
    let peers = PresenceContext.Presence.usePeers ()
    let lock = PresenceContext.Presence.useLock lockRef

    Html.p [
        prop.className "beneath"
        prop.text (sprintf "peers %d lock %b" peers.Length lock.IsSome)
    ]

type private Run = {
    Calls: string list
    CallsAfterUnmount: string list
    Mounts: int
    Warnings: string list
    Text: string
}

[<Emit("setTimeout($0, $1)")>]
let private after (callback: unit -> unit) (ms: int) : unit = jsNative

/// Mount the presence root over a counting transport with the server's
/// answer as `before` says (`None`: not handed over), let it settle, hand over
/// `arrives` when there is one and let it settle again, read the tree, then
/// unmount and read what the unmount sent. `roots` mounts that many roots
/// side by side, as navigations and remounts would.
let private run
    (before: ApiServed option)
    (arrives: ApiServed option)
    (roots: int)
    (report: Result<Run, string> -> unit)
    =
    PresenceMount.resetServerPresence ()
    // The mount listens to the stream only where it sends; keep this
    // process's notification client from opening one.
    NotificationClient.setServerStream NotificationClient.ServerStream.NotServed

    match before with
    | Some ApiServed.NotKnown -> PresenceMount.serverPresenceUnreadable ()
    | Some answer -> PresenceMount.setServerPresence answer
    | None -> ()

    let document = installDom "presence-mount"
    let host = document?getElementById "presence-mount"
    let calls = ResizeArray<string>()
    let mounts = ResizeArray<int>()
    let stopRecording = recordWarnings ()
    let api = countingApi calls
    let root = createRoot host

    let tree =
        Html.div [
            for i in 1..roots do
                PresenceMount.mountWith api "m1" (Beneath mounts)
        ]

    root?render tree |> ignore

    let finish outcome =
        let warnings = stopRecording ()
        PresenceMount.resetServerPresence ()
        NotificationClient.setServerStream NotificationClient.ServerStream.Assumed

        report (
            outcome
            |> Result.map (fun r -> {
                r with
                    Warnings = List.ofArray warnings
            })
        )

    let settle next = after next 150

    let read () =
        let text = textOf host
        let beforeUnmount = List.ofSeq calls
        root?unmount () |> ignore

        settle (fun () ->
            finish (
                Ok {
                    Calls = beforeUnmount
                    CallsAfterUnmount = List.ofSeq calls
                    Mounts = mounts.Count
                    Warnings = []
                    Text = text
                }
            ))

    waitFor host (Shows ".beneath") (fun shown ->
        match shown with
        | Error reason -> finish (Error reason)
        | Ok() ->
            settle (fun () ->
                match arrives with
                | Some answer ->
                    PresenceMount.setServerPresence answer
                    settle read
                | None -> read ()))

let private count (name: string) (calls: string list) =
    calls |> List.filter ((=) name) |> List.length

let tests =
    testList "the presence mount sends only where the server serves presence" [

        testCase "a root sends where the API is served and where it is not known, never otherwise" (fun () ->
            Expect.isTrue (PresenceMount.sendsOn (Some ApiServed.Served)) "served"
            Expect.isTrue (PresenceMount.sendsOn (Some ApiServed.NotKnown)) "not known: as before"
            Expect.isFalse (PresenceMount.sendsOn (Some ApiServed.NotServed)) "not served"
            Expect.isFalse (PresenceMount.sendsOn None) "not yet known")

        testMounted
            "served: the heartbeat runs, the hooks read the roster, and the unmount departs"
            (run (Some ApiServed.Served) None 1)
        <| fun r ->
            Expect.equal (count "Heartbeat" r.Calls) 1 "the first beat is sent at once"
            Expect.equal r.Text "peers 1 lock false" "the roster reaches the views"
            Expect.equal (count "Leave" r.CallsAfterUnmount) 1 "one departure on unmount"
            Expect.isEmpty r.Warnings "no message"

        testMounted
            "not served: nothing is sent, and the hooks read as with no provider"
            (run (Some ApiServed.NotServed) None 1)
        <| fun r ->
            Expect.isEmpty r.CallsAfterUnmount "no heartbeat, no re-read, no departure"
            Expect.equal r.Text "peers 0 lock false" "nobody here, nothing locked"
            Expect.equal r.Warnings.Length 1 "one message"
            Expect.isTrue (r.Warnings.Head.Contains "ClientConfig.Shell.Presence") "naming the app's setting"
            Expect.isTrue (r.Warnings.Head.Contains "ServerConfig.Presence") "and the server's"

        testMounted "not served: one message per page, however many roots mount" (run (Some ApiServed.NotServed) None 3)
        <| fun r ->
            Expect.isEmpty r.CallsAfterUnmount "nothing sent by any root"
            Expect.equal r.Warnings.Length 1 "one message, not one per root"

        testMounted "not yet known: nothing is sent until the answer arrives" (run None None 1)
        <| fun r ->
            Expect.isEmpty r.CallsAfterUnmount "no heartbeat, and so no departure"
            Expect.isEmpty r.Warnings "no message before the answer"

        testMounted
            "not yet known, then served: the heartbeat starts, and the views keep their place"
            (run None (Some ApiServed.Served) 1)
        <| fun r ->
            Expect.equal (count "Heartbeat" r.Calls) 1 "the first beat follows the answer"
            Expect.equal r.Mounts 1 "the view beneath was mounted once, not remounted by the answer"
            Expect.equal r.Text "peers 1 lock false" "and reads the roster"
            Expect.equal (count "Leave" r.CallsAfterUnmount) 1 "it departs on unmount"

        testMounted
            "not yet known, then not served: nothing is sent, and the views keep their place"
            (run None (Some ApiServed.NotServed) 1)
        <| fun r ->
            Expect.isEmpty r.CallsAfterUnmount "nothing sent"
            Expect.equal r.Mounts 1 "the view beneath was mounted once"
            Expect.equal r.Warnings.Length 1 "one message"

        testMounted "unreadable: the heartbeat runs as before" (run (Some ApiServed.NotKnown) None 1)
        <| fun r ->
            Expect.equal (count "Heartbeat" r.Calls) 1 "the first beat is sent"
            Expect.equal (count "Leave" r.CallsAfterUnmount) 1 "and the departure"
            Expect.isEmpty r.Warnings "no message"
    ]