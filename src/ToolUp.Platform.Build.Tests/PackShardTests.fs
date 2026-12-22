// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.PackShardTests

open System
open System.IO
open System.Threading
open Expecto
open ToolUp.Forge
open ToolUp.Platform
open ToolUp.Platform.Build
open ToolUp.Platform.Tests.Support

// ─── One pack run as several processes ────────────────────────────────
//
// The pack divides its lists between the shards (`TestLane.Shards`,
// `TestLaneFilter.shareOf`), the driver runs a process per shard and holds
// their accounts together (`TestPackHost.shardSteps`), and `checks.yml` runs
// one per matrix leg. The defect every case here is shaped against is a list
// that no shard runs while each shard is green.

let private root = GateReconcileTests.repoRoot

let private recorded: TestLane.Shards.Recorded = {
    Seconds = [ "slow", 60.; "slower", 70.; "middling", 30. ]
    Unmeasured = 1.
}

let private many =
    [ "slow"; "slower"; "middling" ] @ [ for i in 1..40 -> sprintf "list %02d" i ]

let private account index held cases : TestLane.Shards.Account = {
    Shard = { Index = index; Count = 2 }
    Registered = [ "a"; "b"; "c" ]
    Held = held
    Cases = cases
    Whole = 6
}

/// A pack of the shape the family's are: plain lists, two under one label and
/// a sequenced group.
let private pack =
    let cases n = [ for i in 1..n -> testCase (string i) ignore ]

    testList "Pack.Tests" [
        testList "one" (cases 3)
        testList "twin" (cases 2)
        testList "twin" (cases 4)
        testSequencedGroup "environment" (testList "group" [ testList "x" (cases 2); testList "y" (cases 1) ])
        testList "five" (cases 5)
    ]

let private shares dropped count =
    [ 1..count ]
    |> List.map (fun index ->
        match TestLaneFilter.shareOf recorded { Index = index; Count = count } dropped pack with
        | Ok share -> share
        | Error why -> failtestf "shard %d of %d: %s" index count why)

let private isRed (verdict: Verdict) =
    match verdict with
    | Verdict.Fail why -> Some why
    | Verdict.Pass _
    | Verdict.Pending _ -> None

/// A step that holds `holds`, is a part of `whole` when one is given, and says
/// when it starts and stops.
let private step name holds part (body: unit -> unit) =
    let run () =
        body ()
        Verdict.Pass(Some 1)

    Aggregate.Beside {
        Leg = Aggregate.legOf name run
        Holds = holds
        Captured = fun _ -> run ()
        Part = part
    }

let private partOf shared : Aggregate.Part option =
    Some {
        Whole = "Pack"
        Shared = shared
        Close = fun shards -> TestPackHost.closeShards (fun _ -> []) (shards |> List.map (fun _ -> Some "")) shards
    }

/// The most of `steps`' bodies that were ever running at once at `degree`,
/// each of which waits up to `patience` for a second one.
let private together (degree: int) (patience: TimeSpan) (steps: (unit -> unit) -> Aggregate.Step list) : int =
    let running = ref 0
    let most = ref 0
    use met = new ManualResetEventSlim(false)

    let body () =
        let now = Interlocked.Increment running
        lock most (fun () -> most.Value <- max most.Value now)

        if now > 1 then
            met.Set()

        met.Wait patience |> ignore
        Interlocked.Decrement running |> ignore

    Aggregate.runSteps "shards" "leg" degree (steps body)
    most.Value

let private checks =
    lazy (File.ReadAllText(Path.Combine(root, ".github", "workflows", "checks.yml")))

let private rows = GateManifest.rows GateManifest.unbound

let tests =
    testList "a pack run as shards" [
        testList "the division of the lists" [
            test "every list is in exactly one shard, at every count" {
                for count in 1..7 do
                    let shards = TestLane.Shards.assign recorded count many
                    Expect.equal shards.Length count "one share per shard"
                    Expect.isEmpty (TestLane.Shards.coverage many shards) (sprintf "whole at %d" count)
            }

            test "it depends on the names and the record, never on the order of registration" {
                Expect.equal
                    (TestLane.Shards.assign recorded 3 (List.rev many))
                    (TestLane.Shards.assign recorded 3 many)
                    "the same division either way"
            }

            test "the recorded costs are what balances it" {
                let cost (keys: string list) =
                    keys
                    |> List.sumBy (fun k ->
                        recorded.Seconds
                        |> List.tryFind (fst >> (=) k)
                        |> Option.map snd
                        |> Option.defaultValue recorded.Unmeasured)

                let loads = TestLane.Shards.assign recorded 3 many |> List.map cost
                Expect.isLessThanOrEqual (List.max loads) 70. "no shard costs more than the dearest list"
                Expect.isGreaterThanOrEqual (List.min loads) 60. "and none is left idle beside it"
            }

            test "a division that loses a list, holds one twice or invents one is red by name" {
                let found =
                    TestLane.Shards.coverage [ "a"; "b"; "c" ] [ [ "a"; "b" ]; [ "b"; "z" ] ]

                Expect.exists found (fun f -> f.Contains "`c`" && f.Contains "no shard") "c is in none"
                Expect.exists found (fun f -> f.Contains "`b`" && f.Contains "1, 2") "b is in both"
                Expect.exists found (fun f -> f.Contains "`z`") "z is registered nowhere"
                Expect.hasLength found 3 "and nothing else is wrong"
            }

            test "two lists under one label are two keys" {
                Expect.equal
                    (TestLane.Shards.keys [ "t"; "u"; "t"; "t" ])
                    [ "t"; "u"; "t (2)"; "t (3)" ]
                    "each list has a key of its own"
            }

            test "the shard variable is refused unless it names a shard" {
                Expect.equal (TestLane.Shards.parse null) (Ok None) "unset runs the pack whole"
                Expect.equal (TestLane.Shards.parse "2/3") (Ok(Some { Index = 2; Count = 3 })) "a shard"

                for raw in [ "0/3"; "4/3"; "2"; "a/b"; "1/2/3"; "-1/3" ] do
                    Expect.isError (TestLane.Shards.parse raw) (sprintf "`%s` is refused" raw)
            }
        ]

        testList "one shard's share of a pack" [
            test "the shares are disjoint, whole, and run the pack's cases once between them" {
                for count in 1..4 do
                    let shares = shares [] count

                    Expect.isEmpty
                        (TestLane.Shards.coverage shares.Head.Registered (shares |> List.map _.Held))
                        "every list once"

                    Expect.equal
                        (shares
                         |> List.sumBy (fun s -> TestLaneFilter.without s.Others pack |> TestLaneFilter.caseCount))
                        (TestLaneFilter.caseCount pack)
                        (sprintf "the shards' cases sum to the pack's at %d" count)
            }

            test "a sequenced group stays whole in one shard" {
                let holding =
                    shares [] 3
                    |> List.map (fun s ->
                        TestLaneFilter.without s.Others pack
                        |> Test.toTestCodeList
                        |> List.filter (fun case -> List.contains "group" case.name)
                        |> List.length)

                Expect.equal (List.sort holding) [ 0; 0; 3 ] "all three of its cases, in one shard"
            }

            test "a list the lane leaves out weighs nothing and is still in one shard" {
                let dear = testList "slower" [ testCase "1" ignore ]

                let pack =
                    testList "Pack.Tests" [ dear; testList "slow" []; testList "middling" []; testList "x" [] ]

                let share dropped index =
                    match TestLaneFilter.shareOf recorded { Index = index; Count = 2 } dropped pack with
                    | Ok s -> s.Held
                    | Error why -> failtest why

                Expect.equal [ share [] 1; share [] 2 ] [ [ "slower"; "x" ]; [ "slow"; "middling" ] ] "all of it"

                Expect.equal
                    [ share [ dear ] 1; share [ dear ] 2 ]
                    [ [ "slow" ]; [ "middling"; "x"; "slower" ] ]
                    "without the dearest, which one shard still holds"
            }

            test "a root of another shape is refused, not run whole by every shard" {
                Expect.isError
                    (TestLaneFilter.shareOf recorded { Index = 1; Count = 2 } [] (testCase "alone" ignore))
                    "nothing to divide"
            }
        ]

        testList "the shards' accounts, held together" [
            test "an account reads back as it was written" {
                let one = account 1 [ "a"; "a \"quoted\" — list\n" ] 4
                Expect.equal (TestLane.Shards.parseAccount (TestLane.Shards.renderAccount one)) (Ok one) "round trip"
                Expect.isError (TestLane.Shards.parseAccount "{}") "a file that is no account says so"
            }

            test "two shards that ran every list once are clean" {
                Expect.isEmpty
                    (TestLane.Shards.accountFindings 2 [ account 2 [ "c" ] 2; account 1 [ "a"; "b" ] 4 ])
                    "in either order"
            }

            test "red for a list in no shard, a list in two, and cases that do not sum" {
                let findings held1 held2 cases =
                    TestLane.Shards.accountFindings 2 [ account 1 held1 4; account 2 held2 cases ]

                Expect.exists (findings [ "a" ] [ "c" ] 2) (fun f -> f.Contains "`b` is in no shard") "in none"

                Expect.exists
                    (findings [ "a"; "b" ] [ "b"; "c" ] 2)
                    (fun f -> f.Contains "`b` is in shards 1, 2")
                    "in two"

                Expect.exists
                    (findings [ "a"; "b" ] [ "c" ] 1)
                    (fun f -> f.Contains "ran 5" && f.Contains "holds 6")
                    "a case neither ran"
            }

            test "red for a shard that did not report, and for shards of different packs" {
                Expect.hasLength (TestLane.Shards.accountFindings 2 [ account 1 [ "a" ] 6 ]) 1 "one of two"

                Expect.exists
                    (TestLane.Shards.accountFindings 2 [
                        account 1 [ "a"; "b" ] 4
                        {
                            account 2 [ "c" ] 2 with
                                Registered = [ "a"; "c" ]
                        }
                    ])
                    (fun f -> f.Contains "registers other lists")
                    "built from different sources"
            }

            test "the leg is red when a shard is, when one wrote no account, and when the accounts disagree" {
                let passed = [ "s1", Verdict.Pass(Some 4); "s2", Verdict.Pass(Some 2) ]

                let close reconcile accounts shards =
                    TestPackHost.closeShards reconcile accounts shards

                let both = [ Some "1"; Some "2" ]

                Expect.equal (close (fun _ -> []) both passed) (Verdict.Pass(Some 6)) "the cases are summed"

                Expect.equal
                    (close (fun _ -> []) both [ passed.Head; "s2", Verdict.Fail "exit 1" ] |> isRed)
                    (Some "s2: exit 1")
                    "a red shard, by name"

                Expect.equal
                    (close (fun _ -> []) [ Some "1"; None ] passed |> isRed)
                    (Some "s2 wrote no account of the lists it ran")
                    "a pack that ran whole, ignoring its shard, is not a green shard"

                Expect.equal
                    (close (fun _ -> [ "`b` is in no shard" ]) both passed |> isRed)
                    (Some "`b` is in no shard")
                    "a gap"
            }

            test "the manifest's reconciliation reads the accounts the pack writes" {
                let sharding =
                    GateManifest.shardingIn TestLane.Lane.Full {
                        Row = "Platform"
                        Count = 2
                        Shared = []
                    }

                let text held index =
                    TestLane.Shards.renderAccount (account index held (List.length held * 2))

                Expect.isEmpty (sharding.Reconcile [ text [ "a"; "b" ] 1; text [ "c" ] 2 ]) "whole"
                Expect.isNonEmpty (sharding.Reconcile [ text [ "a"; "b" ] 1; text [ "b"; "c" ] 2 ]) "one held twice"
                Expect.isNonEmpty (sharding.Reconcile [ text [ "a"; "b" ] 1; "not an account" ]) "one unread"
            }
        ]

        testList "the driver's steps" [
            test "the shards of a pack run side by side, past a variable they share" {
                let holds = Set.ofList [ "env:READ" ]

                let steps body = [
                    step "Pack 1" holds (partOf holds) body
                    step "Pack 2" holds (partOf holds) body
                ]

                Expect.equal (together 4 (TimeSpan.FromSeconds 30.) steps) 2 "both at once"

                Expect.equal
                    (Gate.lastRun () |> List.map (fun (name, verdict, _) -> name, verdict))
                    [ "Pack", Verdict.Pass(Some 2) ]
                    "reported as the one leg, with their cases summed"
            }

            test "shards that hold anything else in common do not overlap, nor does another leg holding what they share" {
                let read = Set.ofList [ "env:READ" ]
                let store = Set.ofList [ "env:READ"; "env:STORE" ]
                let short = TimeSpan.FromMilliseconds 50.

                Expect.equal
                    (together 4 short (fun body -> [
                        step "Pack 1" store (partOf read) body
                        step "Pack 2" store (partOf read) body
                    ]))
                    1
                    "a store both would write keeps them apart"

                Expect.equal
                    (together 4 short (fun body -> [
                        step "Pack 1" read (partOf read) body
                        step "Other" read None body
                    ]))
                    1
                    "what the shards may share still keeps another pack off them"
            }

            test "with one job they run one after another, in order, and are still the one leg" {
                let order = ResizeArray<string>()
                let part = partOf Set.empty

                Aggregate.runSteps "shards" "leg" 1 [
                    for name in [ "Pack 1"; "Pack 2" ] do
                        yield step name Set.empty part (fun () -> order.Add name)
                    yield step "Other" Set.empty None (fun () -> order.Add "Other")
                ]

                Expect.equal (List.ofSeq order) [ "Pack 1"; "Pack 2"; "Other" ] "the order given"

                Expect.equal
                    (Gate.lastRun () |> List.map (fun (name, _, _) -> name))
                    [ "Pack"; "Other" ]
                    "one line for the pack"
            }

            test "one shard on its own needs the subset it is part of, and must be a shard of the row" {
                let ask = Gate.shardsToRun [ "Platform", 3 ]
                Expect.equal (ask None None) (Ok(Map.ofList [ "Platform", [ 1; 2; 3 ] ])) "unasked, every shard"
                Expect.equal (ask (Some "platform") (Some "2/3")) (Ok(Map.ofList [ "Platform", [ 2 ] ])) "the one asked"

                Expect.isError (ask None (Some "2/3")) "a whole lane that ran a third of a pack is refused"

                for asked in [ "2/4"; "4/3"; "0/3"; "2"; "" ] do
                    Expect.isError (ask (Some "platform") (Some asked)) (sprintf "`%s` is refused" asked)

                Expect.isError
                    (Gate.shardsToRun [] (Some "samples") (Some "1/3"))
                    "a subset with no sharded row would ignore it"
            }
        ]

        testList "the declaration" [
            test "each sharded row is a pack the full lane runs, whose Program.fs records its costs" {
                for declared in GateManifest.shardedRows do
                    match GateManifest.localRows rows |> List.tryFind (fun r -> r.Name = declared.Row) with
                    | None -> failtestf "`%s` is no row of the full lane" declared.Row
                    | Some row ->
                        match row.Kind with
                        | LegKind.ExpectoPack project ->
                            Expect.stringContains
                                (File.ReadAllText(Path.Combine(root, Path.GetDirectoryName project, "Program.fs")))
                                "PackEntry.runSharded"
                                "a pack that cannot divide its lists would write no account"
                        | LegKind.Body _
                        | LegKind.Script _ -> failtestf "`%s` is no pack" declared.Row

                        for name in declared.Shared do
                            Expect.contains row.Reads (Input.Env name) "what its shards share is what the row declares"

                        Expect.isGreaterThan declared.Count 1 "one shard is no declaration"
            }

            test "only the lanes that run the pack in full, or near it, run it as shards" {
                let counts =
                    TestLane.accepted
                    |> List.map (fun name ->
                        match TestLane.parse name with
                        | Ok lane -> name, (GateManifest.shardingIn lane GateManifest.shardedRows.Head).Count
                        | Error _ -> failtestf "`%s` is no lane" name)
                    |> List.filter (fun (_, count) -> count > 1)
                    |> List.map fst

                Expect.equal (List.sort counts) [ "fast"; "full" ] "the lanes"
            }

            test "checks.yml runs one leg per shard, and gate-check requires every one of them" {
                let jobs = GateManifest.shardedJobs rows
                Expect.equal (jobs |> List.map fst) [ GateManifest.VerifyPlatformJob ] "the jobs that run a sharded row"
                Expect.isEmpty (GateManifest.shardJobFindings jobs checks.Value) "`Gate --render` writes the matrix"
                Expect.equal (GateManifest.renderJobShards jobs checks.Value) checks.Value "the render moves nothing"

                let more = jobs |> List.map (fun (job, count) -> job, count + 1)
                let found = GateManifest.shardJobFindings more checks.Value
                Expect.exists found (fun f -> f.Contains "shard: [1, 2, 3, 4]") "a matrix one leg short is red"

                Expect.exists
                    found
                    (fun f -> f.Contains "verify-platform (4)")
                    "and so is a gate-check that would not miss the leg"

                Expect.stringContains
                    (GateManifest.renderJobShards more checks.Value)
                    "        shard: [1, 2, 3, 4]"
                    "the render writes the count"

                Expect.stringContains
                    checks.Value
                    "VerifyAll --subset platform --shard ${{ matrix.shard }}/${{ strategy.job-total }}"
                    "each leg asks for its own shard of as many as there are legs"
            }
        ]
    ]