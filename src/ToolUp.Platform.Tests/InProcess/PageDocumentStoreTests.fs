// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.PageDocumentStoreTests

// The page store and the layer fold. Two halves:
//
//   * the fold and its inverse, pure — determinism, a conflict that names
//     both acts and is never dropped, and apply-then-invert as identity over
//     generated trees and ops (a seeded hand-rolled generator, the pack's
//     convention: no FsCheck here);
//   * the store in-process over the real `DataObjectStore`,
//     `PermissionStore` and event-store audit log on in-memory blobs — the
//     role gate, the audit rows, the content hash against the object
//     store's, seed / re-seed / detach, and the permission document's
//     `pages` round trip.

open System
open System.IO
open System.Text
open Expecto
open Fuaran.Core
open Fuaran.UI
open Fuaran.UI.Types
open Fuaran.UI.Ops
open Fuaran.UI.Ops.Types
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Scope.PermissionStore
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs.SmokeTests
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Compose.Middleware
open ToolUp.Platform.Config
open ToolUp.Platform.Scope.SurfaceEnforcement
open ToolUp.Facts.Presentation
open Microsoft.Extensions.DependencyInjection

// ── Trees ──────────────────────────────────────────────────────────────

let private heading (id: string) (text: string) : Node<unit> =
    Fuaran.heading id {
        Defaults.heading with
            Level = 2
            Text = TextSource.Literal text
    }

let private box (id: string) (children: Node<unit> list) : Node<unit> =
    Fuaran.box id {
        Defaults.box with
            Children = children
    }

let private bytesOf (node: Node<unit>) = PageLayers.encodeDocument node

/// root ─ header(title) ─ body(a, b, c)
let private seedTree: Node<unit> =
    box "root" [
        box "header" [ heading "title" "Daily trade" ]
        box "body" [ heading "a" "Revenue"; heading "b" "Units"; heading "c" "Margin" ]
    ]

let private record (layer: PageLayer) (principal: string) (ops: TreeOp<unit> list) : LayerStream =
    let records =
        ops
        |> List.fold (fun records op -> OpStream.appendChainOnly PageLayers.stream (Actor.Human "author") op records) []

    {
        LayerStream.Layer = layer
        Principal = principal
        Records = records
    }

let private retitle (id: string) (text: string) : TreeOp<unit> =
    TreeOp.EditNode(
        NodeId id,
        NodeKind.Heading {
            Defaults.heading with
                Level = 2
                Text = TextSource.Literal text
        }
    )

// ── The generator ──────────────────────────────────────────────────────

let private randomTree (rng: Random) : Node<unit> =
    let mutable next = 0

    let fresh prefix =
        next <- next + 1
        sprintf "%s%d" prefix next

    // A third of the nodes carry a style of their own, so an inverse that
    // restored the default rather than the node's own style is caught.
    let styled (n: Node<unit>) =
        match rng.Next 3 with
        | 0 -> {
            n with
                Style =
                    Some {
                        Defaults.style with
                            Tone = ToneVariant.Warning
                    }
          }
        | _ -> n

    let rec node depth =
        if depth >= 3 || rng.Next 3 = 0 then
            heading (fresh "h") (fresh "t") |> styled
        else
            box (fresh "b") [ for _ in 1 .. rng.Next(0, 4) -> node (depth + 1) ] |> styled

    box "root" [ for _ in 1 .. rng.Next(1, 4) -> node 1 ]

let private nodesOf (tree: Node<unit>) : Node<unit> list =
    let rec walk (n: Node<unit>) =
        n
        :: (Introspect.getChildren n.Kind |> Option.defaultValue [] |> List.collect walk)

    walk tree

let private styles = [
    {
        Defaults.style with
            Tone = ToneVariant.Success
    }
    {
        Defaults.style with
            Tone = ToneVariant.Critical
    }
    Defaults.style
]

let rec private randomOp (rng: Random) (tree: Node<unit>) (serial: int) : TreeOp<unit> =
    let nodes = nodesOf tree
    let pick (xs: 'a list) = List.item (rng.Next(List.length xs)) xs

    let boxes =
        nodes |> List.filter (fun n -> Introspect.getChildren n.Kind |> Option.isSome)

    let nonRoot = nodes |> List.filter (fun n -> n.Id <> "root")

    let headings =
        nodes |> List.filter (fun n -> Introspect.getChildren n.Kind |> Option.isNone)

    match rng.Next 8 with
    | 0 -> TreeOp.InsertChild(NodeId (pick boxes).Id, heading (sprintf "new%d" serial) "inserted")
    | 1 when not nonRoot.IsEmpty -> TreeOp.RemoveNode(NodeId (pick nonRoot).Id)
    | 2 when not nonRoot.IsEmpty -> TreeOp.MoveNode(NodeId (pick nonRoot).Id, NodeId (pick boxes).Id)
    | 3 ->
        let parent = pick boxes
        let children = Introspect.getChildren parent.Kind |> Option.defaultValue []

        let shuffled =
            children |> List.map (fun c -> NodeId c.Id) |> List.sortBy (fun _ -> rng.Next())

        TreeOp.ReorderChildren(NodeId parent.Id, shuffled)
    | 4 -> TreeOp.UpdateStyle(NodeId (pick nodes).Id, pick styles)
    | 5 when not headings.IsEmpty -> retitle (pick headings).Id (sprintf "retitled %d" serial)
    | 6 ->
        let first = randomOp rng tree (serial * 10 + 1)

        match Apply.apply first tree with
        | Ok after -> TreeOp.Batch [ first; randomOp rng after (serial * 10 + 2) ]
        | Error _ -> TreeOp.Batch [ first ]
    | _ -> TreeOp.InsertChild(NodeId "root", box (sprintf "nb%d" serial) [ heading (sprintf "nh%d" serial) "x" ])

// ── The fold ───────────────────────────────────────────────────────────

let private foldTests =
    testList "the fold" [

        test "platform, team and individual fold to one document, deterministically" {
            let platform =
                record PageLayer.Platform "platform" [ retitle "title" "Daily trade, by site" ]

            let team =
                record PageLayer.Team "t1" [
                    TreeOp.ReorderChildren(NodeId "body", [ NodeId "c"; NodeId "a"; NodeId "b" ])
                ]

            let own = record PageLayer.Individual "alice" [ retitle "a" "Revenue (mine)" ]
            let first = PageLayers.fold seedTree [ own; team; platform ]
            let second = PageLayers.fold seedTree [ platform; team; own ]

            Expect.isEmpty first.Conflicts "nothing conflicts"
            Expect.equal (bytesOf first.Document) (bytesOf second.Document) "the order passed in does not matter"

            let expected =
                box "root" [
                    box "header" [ heading "title" "Daily trade, by site" ]
                    box "body" [ heading "c" "Margin"; heading "a" "Revenue (mine)"; heading "b" "Units" ]
                ]

            Expect.equal (bytesOf first.Document) (bytesOf expected) "every layer applied, platform first"
        }

        test
            "a section tabbed by structural ops keeps a lower layer's later edits; re-stating its children drops them silently" {
            let card (id: string) (label: string) (children: Node<unit> list) =
                Fuaran.box id {
                    Defaults.box with
                        Role = BoxRole.Section
                        Heading = Some(TextSource.Literal label)
                        Children = children
                }

            let tabSet (children: Node<unit> list) =
                Fuaran.tabs "body-tabs" {
                    Defaults.tabs with
                        ActiveIndex = Binding.State("body-tabs", Some 0)
                        Children = children
                }

            // The platform's edits under the section, made after the team tabbed it.
            let platform =
                record PageLayer.Platform "platform" [
                    retitle "a" "Revenue (net)"
                    TreeOp.InsertChild(NodeId "body", heading "d" "Returns")
                ]

            let structural =
                record PageLayer.Team "t1" [
                    TreeOp.InsertChild(NodeId "body", tabSet [])
                    TreeOp.InsertChild(NodeId "body-tabs", card "one" "One" [])
                    TreeOp.InsertChild(NodeId "body-tabs", card "two" "Two" [])
                    TreeOp.MoveNode(NodeId "a", NodeId "one")
                    TreeOp.MoveNode(NodeId "b", NodeId "one")
                    TreeOp.MoveNode(NodeId "c", NodeId "two")
                ]

            let kept = PageLayers.fold seedTree [ platform; structural ]
            Expect.isEmpty kept.Conflicts "nothing conflicts"

            Expect.equal
                (bytesOf kept.Document)
                (bytesOf (
                    box "root" [
                        box "header" [ heading "title" "Daily trade" ]
                        box "body" [
                            heading "d" "Returns"
                            tabSet [
                                card "one" "One" [ heading "a" "Revenue (net)"; heading "b" "Units" ]
                                card "two" "Two" [ heading "c" "Margin" ]
                            ]
                        ]
                    ]
                ))
                "the lower layer's retitle and added block both survive"

            // The same tabs written as one edit of the section, as the team saw it.
            let restated =
                record PageLayer.Team "t1" [
                    TreeOp.EditNode(
                        NodeId "body",
                        NodeKind.Box {
                            Defaults.box with
                                Children = [
                                    tabSet [
                                        card "one" "One" [ heading "a" "Revenue"; heading "b" "Units" ]
                                        card "two" "Two" [ heading "c" "Margin" ]
                                    ]
                                ]
                        }
                    )
                ]

            let clobbered = PageLayers.fold seedTree [ platform; restated ]

            Expect.isEmpty clobbered.Conflicts "the loss raises no conflict: that is why the verb never emits it"
            let ids = Introspect.allNodeIds clobbered.Document
            Expect.isFalse (List.contains (NodeId "d") ids) "the lower layer's block is gone"

            Expect.isFalse ((bytesOf clobbered.Document).Contains "Revenue (net)") "and so is its retitle"
        }

        test "an individual op whose target the team removed is a conflict naming both acts, never dropped" {
            let team =
                record PageLayer.Team "t1" [ retitle "b" "Volume"; TreeOp.RemoveNode(NodeId "a") ]

            let own =
                record PageLayer.Individual "alice" [ retitle "a" "Revenue (mine)"; retitle "c" "Margin %" ]

            let fold = PageLayers.fold seedTree [ team; own ]

            match fold.Conflicts with
            | [ conflict ] ->
                Expect.equal conflict.Act.Layer PageLayer.Individual "the conflicting op is the individual's"
                Expect.equal conflict.Act.Seq 0 "its first act"

                Expect.equal
                    (PageLayers.encodeOp conflict.Op)
                    (PageLayers.encodeOp (retitle "a" "Revenue (mine)"))
                    "the op itself is carried"

                match conflict.Cause with
                | ConflictCause.Removed(NodeId "a", by) ->
                    Expect.equal
                        by
                        {
                            LayerAct.Layer = PageLayer.Team
                            Principal = "t1"
                            Seq = 1
                        }
                        "the team's removing act is named"
                | other -> failtestf "expected Removed naming the team's act, got %A" other
            | other -> failtestf "expected exactly one conflict, got %A" other

            Expect.isNone (Introspect.findNode (NodeId "a") fold.Document) "the removal stands"

            Expect.equal
                (Introspect.findNode (NodeId "c") fold.Document
                 |> Option.map (fun n -> bytesOf n))
                (Some(bytesOf (heading "c" "Margin %")))
                "the individual's other op still applies"
        }

        test "an op on a node the seed no longer holds is NotInDocument" {
            let own = record PageLayer.Individual "alice" [ retitle "gone" "x" ]
            let fold = PageLayers.fold seedTree [ own ]

            match fold.Conflicts with
            | [ {
                    Cause = ConflictCause.NotInDocument(NodeId "gone")
                } ] -> ()
            | other -> failtestf "expected NotInDocument, got %A" other
        }

        test "a conflicting member of a batch is diagnosed at the member" {
            let team = record PageLayer.Team "t1" [ TreeOp.RemoveNode(NodeId "b") ]

            let own =
                record PageLayer.Individual "alice" [ TreeOp.Batch [ retitle "a" "ok"; retitle "b" "removed below" ] ]

            match (PageLayers.fold seedTree [ team; own ]).Conflicts with
            | [ {
                    Cause = ConflictCause.Removed(NodeId "b",
                                                  {
                                                      LayerAct.Layer = PageLayer.Team
                                                      Seq = 0
                                                  })
                } ] -> ()
            | other -> failtestf "expected the batch's second member named, got %A" other
        }

        test "ops outside the stored vocabulary are refused, by name" {
            Expect.equal (PageLayers.outsideVocabulary (TreeOp.ReplaceRoot seedTree)) (Some "ReplaceRoot") "ReplaceRoot"

            Expect.equal
                (PageLayers.outsideVocabulary (TreeOp.Batch [ retitle "a" "x"; TreeOp.ReplaceRoot seedTree ]))
                (Some "ReplaceRoot")
                "inside a batch too"

            match PageLayers.invert (TreeOp.ReplaceRoot seedTree) seedTree with
            | Error(NotInvertible.OutsideVocabulary "ReplaceRoot") -> ()
            | other -> failtestf "expected OutsideVocabulary, got %A" other
        }

        test "a stored op round-trips through the canonical JSON" {
            let op =
                TreeOp.Batch [ retitle "a" "x"; TreeOp.MoveNode(NodeId "a", NodeId "header") ]

            match PageLayers.decodeOp (PageLayers.encodeOp op) with
            | Ok back -> Expect.equal (PageLayers.encodeOp back) (PageLayers.encodeOp op) "same bytes"
            | Error e -> failtestf "did not decode: %s" e
        }
    ]

let private inverseTests =
    testList "the inverse" [

        test "apply then invert is identity over generated trees and ops" {
            let rng = Random 1165
            let mutable applied = 0
            let mutable kinds = Set.empty

            for trial in 1..400 do
                let tree = randomTree rng
                let op = randomOp rng tree trial

                match Apply.apply op tree with
                | Error _ -> ()
                | Ok after ->
                    applied <- applied + 1
                    kinds <- kinds.Add(TreeOp.kindName op)

                    match PageLayers.invert op tree with
                    | Error e -> failtestf "trial %d: no inverse for %s: %A" trial (PageLayers.encodeOp op) e
                    | Ok inverse ->
                        match Apply.apply inverse after with
                        | Error e -> failtestf "trial %d: the inverse did not apply: %A" trial e
                        | Ok back ->
                            Expect.equal
                                (bytesOf back)
                                (bytesOf tree)
                                (sprintf "trial %d: %s undone" trial (PageLayers.encodeOp op))

            // The property is vacuous if the generator stopped producing ops
            // that apply, or stopped covering the vocabulary.
            Expect.isGreaterThan applied 250 "most generated ops apply"

            Expect.equal
                kinds
                (set [
                    "InsertChild"
                    "RemoveNode"
                    "MoveNode"
                    "ReorderChildren"
                    "UpdateStyle"
                    "EditNode"
                    "Batch"
                ])
                "every generated kind was exercised"
        }

        test "a script inverts to its members' inverses in reverse order" {
            let rng = Random 51165

            for trial in 1..100 do
                let tree = randomTree rng

                let script, after =
                    [ 1..4 ]
                    |> List.fold
                        (fun (ops, state) i ->
                            let op = randomOp rng state (trial * 100 + i)

                            match Apply.apply op state with
                            | Ok next -> ops @ [ op ], next
                            | Error _ -> ops, state)
                        ([], tree)

                match PageLayers.invertAll script tree with
                | Error(i, e) -> failtestf "trial %d: op %d has no inverse: %A" trial i e
                | Ok inverses ->
                    let back =
                        inverses
                        |> List.fold (fun state op -> state |> Result.bind (Apply.apply op)) (Ok after)

                    match back with
                    | Ok back -> Expect.equal (bytesOf back) (bytesOf tree) (sprintf "trial %d undone" trial)
                    | Error e -> failtestf "trial %d: the inverse script did not apply: %A" trial e
        }

        test "an op that does not apply has no inverse" {
            match PageLayers.invert (TreeOp.RemoveNode(NodeId "absent")) seedTree with
            | Error(NotInvertible.DoesNotApply _) -> ()
            | other -> failtestf "expected DoesNotApply, got %A" other
        }
    ]

// ── The store ──────────────────────────────────────────────────────────

let private silentLogger =
    { new ILogger with
        member _.Debug _ = ()
        member _.Info _ = ()
        member _.Warn _ = ()
        member _.Error(_, _) = ()
    }

type private Rig = {
    Store: IPageDocumentStore
    Objects: IDataObjectStore
    Permissions: IPermissionStore
    Audit: IAuditLog
}

let private roleTable =
    Map.ofList [
        ("t1", "owner"), TeamRole.Owner
        ("t1", "lead"), TeamRole.Admin
        ("t1", "member"), TeamRole.Member
        ("t1", "alice"), TeamRole.Member
        ("t2", "owner2"), TeamRole.Owner
    ]

let private rig (options: PageStoreOptions) : Rig =
    let objects = DataObjectStore(InMemoryBlobStorage()) :> IDataObjectStore
    let permissions = PermissionStore(InMemoryBlobStorage()) :> IPermissionStore

    let audit =
        AuditLog.EventStoreAuditLog(InMemoryEventStore.InMemoryEventStore(), silentLogger) :> IAuditLog

    let roles: TeamProviderResolver.TeamRoleLookup =
        fun team user -> async { return Map.tryFind (team, user) roleTable }

    {
        Store = BlobPageDocumentStore(objects, permissions, roles, audit, options) :> IPageDocumentStore
        Objects = objects
        Permissions = permissions
        Audit = audit
    }

let private teamScope (teamId: string) =
    StorageScopeResolver.ScopeResolution.ofStorageScope (StorageScope.ofKey true (ScopeKey.Team(TeamId teamId)))

let private member' (userId: string) (teamId: string) =
    AccessContexts.forSubject (TeamMember(userId, teamId))

let private admin (teamId: string) = {
    member' "operator" teamId with
        PlatformRole = Some PlatformRole.PlatformAdmin
}

let private page = {
    PageRef.Module = "trade"
    Page = "daily"
}

let private seedOf (tree: Node<unit>) : PageSeed = {
    PageSeed.Document = Encoding.UTF8.GetBytes(bytesOf tree)
    Sidecar = Some(Encoding.UTF8.GetBytes """{"demanded":"opaque"}""")
}

let private run (a: Async<'T>) = Async.RunSynchronously a

let private expectOk (label: string) (r: Result<'T, PageStoreError>) : 'T =
    match r with
    | Ok v -> v
    | Error e -> failtestf "%s: %A" label e

let private trail (rig: Rig) (stream: string) (kind: string) =
    rig.Audit.GetAuditTrail(AuditScope.shard stream, None, Some kind) |> run

let private seeded (options: PageStoreOptions) =
    let rig = rig options

    rig.Store.Seed(teamScope "t1", admin "t1", page, seedOf seedTree)
    |> run
    |> expectOk "seed"
    |> ignore

    rig

let private platformTrail = AuditScope.streamKey AuditScope.PlatformScope

let private storeTests =
    testList "the store" [

        test "the seed is written once, by a platform admin, and audited" {
            let rig = rig PageStoreOptions.defaults

            match rig.Store.Seed(teamScope "t1", admin "t1", page, seedOf seedTree) |> run with
            | Ok(SeedOutcome.Seeded(1, hash)) ->
                Expect.equal hash (PageLayers.digest (bytesOf seedTree)) "the seed hash is the canonical bytes'"
            | other -> failtestf "expected Seeded at version 1, got %A" other

            match rig.Store.Seed(teamScope "t1", admin "t1", page, seedOf seedTree) |> run with
            | Ok(SeedOutcome.AlreadySeeded _) -> ()
            | other -> failtestf "expected AlreadySeeded, got %A" other

            let changed = box "root" [ heading "title" "A new default" ]

            match rig.Store.Seed(teamScope "t1", admin "t1", page, seedOf changed) |> run with
            | Ok(SeedOutcome.Diverged _) -> ()
            | other -> failtestf "a differing seed is never applied silently; got %A" other

            match trail rig platformTrail "PageReseeded" with
            | [ PageReseeded p ] ->
                Expect.equal p.PreviousSeedHash None "the first seed"
                Expect.equal p.ActorId "operator" "attributed"
            | other -> failtestf "expected one PageReseeded row, got %A" other
        }

        test "a team owner's seed is refused and the refusal audited" {
            let rig = rig PageStoreOptions.defaults

            match
                rig.Store.Seed(teamScope "t1", member' "owner" "t1", page, seedOf seedTree)
                |> run
            with
            | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, PageLayer.Platform)) -> ()
            | other -> failtestf "expected GrantMissing SavePlatform, got %A" other

            match trail rig "t1" "PageWriteRefused" with
            | [ PageWriteRefused p ] ->
                Expect.equal (p.Act, p.Reason, p.MissingGrant) ("seed", "grant-missing", Some "save-platform") "named"
            | other -> failtestf "expected one refusal row, got %A" other
        }

        test "a member's save to the team layer is refused and audited; an owner's lands with a PageSaved row" {
            let rig = seeded PageStoreOptions.defaults

            let ops = [
                TreeOp.ReorderChildren(NodeId "body", [ NodeId "b"; NodeId "a"; NodeId "c" ])
            ]

            match
                rig.Store.AppendOps(teamScope "t1", member' "member" "t1", page, PageLayer.Team, ops, None)
                |> run
            with
            | Error(PageStoreError.GrantMissing(PageGrant.SaveTeam, PageLayer.Team)) -> ()
            | other -> failtestf "expected GrantMissing SaveTeam, got %A" other

            match trail rig "t1" "PageWriteRefused" with
            | [ PageWriteRefused p ] ->
                Expect.equal
                    (p.Layer, p.ActorId, p.Act)
                    ("team", "member", "append")
                    "the refusal names layer and actor"

                Expect.equal p.OpsHash (PageLayers.opsHash ops) "and the ops it carried"
            | other -> failtestf "expected one refusal row, got %A" other

            let receipt =
                rig.Store.AppendOps(teamScope "t1", member' "owner" "t1", page, PageLayer.Team, ops, None)
                |> run
                |> expectOk "owner save"

            match trail rig "t1" "PageSaved" with
            | [ PageSaved p ] ->
                Expect.equal
                    (p.Layer, p.Principal, p.ActorId, p.Act, p.OpCount)
                    ("team", "t1", "owner", "append", 1)
                    "named"

                Expect.equal p.OpsHash (PageLayers.opsHash ops) "the ops hash"
                Expect.equal p.DocumentHash receipt.DocumentHash "the resulting document hash"
                Expect.equal p.ChainHead receipt.ChainHead "the chain head"
            | other -> failtestf "expected one PageSaved row, got %A" other

            let lead =
                rig.Store.AppendOps(
                    teamScope "t1",
                    member' "lead" "t1",
                    page,
                    PageLayer.Team,
                    [ retitle "a" "x" ],
                    None
                )
                |> run

            Expect.isOk lead "a team Admin saves the team layer too"
        }

        test "an explicit SaveTeam grant lets a member save; a SavePlatform grant in a team's own document does not" {
            let rig = seeded PageStoreOptions.defaults

            rig.Permissions.SetTeamPermissions(
                (TeamId "t1"),
                {
                    TeamPermissions.empty with
                        Pages = Map.ofList [ "member", [ PageGrant.SaveTeam; PageGrant.SavePlatform ] ]
                }
            )
            |> run
            |> ignore

            let ops = [ retitle "a" "Granted" ]

            rig.Store.AppendOps(teamScope "t1", member' "member" "t1", page, PageLayer.Team, ops, None)
            |> run
            |> expectOk "granted member"
            |> ignore

            match
                rig.Store.AppendOps(teamScope "t1", member' "member" "t1", page, PageLayer.Platform, ops, None)
                |> run
            with
            | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, _)) -> ()
            | other -> failtestf "a team's document cannot grant the platform layer; got %A" other
        }

        test "SavePlatform is honoured from the deployment's platform-grant team" {
            let rig =
                seeded {
                    PageStoreOptions.defaults with
                        PlatformGrantTeam = Some "ops"
                }

            rig.Permissions.SetTeamPermissions(
                (TeamId "ops"),
                {
                    TeamPermissions.empty with
                        Pages = Map.ofList [ "member", [ PageGrant.SavePlatform ] ]
                }
            )
            |> run
            |> ignore

            rig.Store.AppendOps(
                teamScope "t1",
                member' "member" "t1",
                page,
                PageLayer.Platform,
                [ retitle "title" "x" ],
                None
            )
            |> run
            |> expectOk "platform-grant team member"
            |> ignore
        }

        test "the individual layer is off by default, refused by name" {
            let rig = seeded PageStoreOptions.defaults

            match
                rig.Store.AppendOps(
                    teamScope "t1",
                    member' "alice" "t1",
                    page,
                    PageLayer.Individual,
                    [ retitle "a" "x" ],
                    None
                )
                |> run
            with
            | Error(PageStoreError.LayerDisabled PageLayer.Individual) -> ()
            | other -> failtestf "expected LayerDisabled, got %A" other

            match trail rig "t1" "PageWriteRefused" with
            | [ PageWriteRefused p ] -> Expect.equal p.Reason "layer-disabled" "audited"
            | other -> failtestf "expected one refusal row, got %A" other
        }

        test "platform, team and individual fold to one document whose content hash is the object store's" {
            let rig =
                seeded {
                    PageStoreOptions.defaults with
                        IndividualLayer = IndividualLayer.EveryViewer
                }

            let save who layer ops =
                rig.Store.AppendOps(teamScope "t1", who, page, layer, ops, None)
                |> run
                |> expectOk "save"
                |> ignore

            save (admin "t1") PageLayer.Platform [ retitle "title" "Daily trade, by site" ]
            save (member' "owner" "t1") PageLayer.Team [ TreeOp.RemoveNode(NodeId "b") ]
            save (member' "alice" "t1") PageLayer.Individual [ retitle "c" "Margin %" ]

            let folded =
                rig.Store.ReadFolded(teamScope "t1", member' "alice" "t1", page)
                |> run
                |> expectOk "fold"

            let again =
                rig.Store.ReadFolded(teamScope "t1", member' "alice" "t1", page)
                |> run
                |> expectOk "fold"

            Expect.isEmpty folded.Conflicts "nothing conflicts"
            Expect.equal folded.ContentHash again.ContentHash "deterministic"

            Expect.equal
                (folded.Layers |> List.map _.Key.Layer)
                [ PageLayer.Platform; PageLayer.Team; PageLayer.Individual ]
                "three layers"

            let stored =
                rig.Objects.Save(
                    "t1",
                    "probe/folded",
                    folded.Document,
                    "probe",
                    "test",
                    Map.empty,
                    VersioningPolicy.Versioned
                )
                |> run

            match stored with
            | Ok meta ->
                Expect.equal folded.ContentHash meta.ContentHash "the object store hashes the folded bytes identically"
            | Error e -> failtestf "probe save failed: %A" e

            let expected =
                box "root" [
                    box "header" [ heading "title" "Daily trade, by site" ]
                    box "body" [ heading "a" "Revenue"; heading "c" "Margin %" ]
                ]

            Expect.equal (Encoding.UTF8.GetString folded.Document) (bytesOf expected) "the folded document"

            // Another member of the team sees the team layer, not alice's.
            let other =
                rig.Store.ReadFolded(teamScope "t1", member' "member" "t1", page)
                |> run
                |> expectOk "fold"

            Expect.equal (other.Layers |> List.length) 2 "platform and team only"
        }

        test "an individual op whose target the team removed later is reported, naming both acts" {
            let rig =
                seeded {
                    PageStoreOptions.defaults with
                        IndividualLayer = IndividualLayer.EveryViewer
                }

            rig.Store.AppendOps(
                teamScope "t1",
                member' "alice" "t1",
                page,
                PageLayer.Individual,
                [ retitle "a" "Mine" ],
                None
            )
            |> run
            |> expectOk "alice"
            |> ignore

            rig.Store.AppendOps(
                teamScope "t1",
                member' "owner" "t1",
                page,
                PageLayer.Team,
                [ TreeOp.RemoveNode(NodeId "a") ],
                None
            )
            |> run
            |> expectOk "owner"
            |> ignore

            let folded =
                rig.Store.ReadFolded(teamScope "t1", member' "alice" "t1", page)
                |> run
                |> expectOk "fold"

            match folded.Conflicts with
            | [ {
                    Act = {
                              LayerAct.Layer = PageLayer.Individual
                              Principal = "alice"
                              Seq = 0
                          }
                    Cause = ConflictCause.Removed(NodeId "a",
                                                  {
                                                      LayerAct.Layer = PageLayer.Team
                                                      Principal = "t1"
                                                      Seq = 0
                                                  })
                } ] -> ()
            | other -> failtestf "expected one conflict naming both acts, got %A" other

            // A save whose ops would not apply is refused, never stored.
            match
                rig.Store.AppendOps(
                    teamScope "t1",
                    member' "alice" "t1",
                    page,
                    PageLayer.Individual,
                    [ retitle "a" "again" ],
                    None
                )
                |> run
            with
            | Error(PageStoreError.OpsDoNotApply [ { Cause = ConflictCause.Removed _ } ]) -> ()
            | other -> failtestf "expected OpsDoNotApply, got %A" other
        }

        test "re-seed re-folds the overlays and reports their conflicts; detach stops a seed being offered" {
            let rig = seeded PageStoreOptions.defaults

            rig.Store.AppendOps(
                teamScope "t1",
                member' "owner" "t1",
                page,
                PageLayer.Team,
                [ retitle "b" "Volume" ],
                None
            )
            |> run
            |> expectOk "team"
            |> ignore

            let release =
                box "root" [
                    box "header" [ heading "title" "Daily trade" ]
                    box "body" [ heading "a" "Revenue" ]
                ]

            match
                rig.Store.Reseed(teamScope "t1", member' "owner" "t1", page, seedOf release)
                |> run
            with
            | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, _)) -> ()
            | other -> failtestf "re-seed is a platform act; got %A" other

            let receipt =
                rig.Store.Reseed(teamScope "t1", admin "t1", page, seedOf release)
                |> run
                |> expectOk "reseed"

            match receipt.Folded.Conflicts with
            | [ {
                    Act = { LayerAct.Layer = PageLayer.Team }
                    Cause = ConflictCause.NotInDocument(NodeId "b")
                } ] -> ()
            | other -> failtestf "expected the team's op on the dropped node reported, got %A" other

            match trail rig platformTrail "PageReseeded" with
            | latest :: _ ->
                match latest with
                | PageReseeded p ->
                    Expect.equal p.ConflictCount 1 "the conflict counted"
                    Expect.isSome p.PreviousSeedHash "the replaced seed named"
                | other -> failtestf "unexpected %A" other
            | [] -> failtest "no PageReseeded row"

            rig.Store.Detach(teamScope "t1", admin "t1", page)
            |> run
            |> expectOk "detach"
            |> ignore

            match rig.Store.Seed(teamScope "t1", admin "t1", page, seedOf seedTree) |> run with
            | Ok(SeedOutcome.Detached _) -> ()
            | other -> failtestf "a detached page is not offered a seed; got %A" other

            Expect.equal (trail rig platformTrail "PageDetached" |> List.length) 1 "the detach audited"
        }

        test "reset removes an overlay; the layer folds to the one below" {
            let rig = seeded PageStoreOptions.defaults

            rig.Store.AppendOps(
                teamScope "t1",
                member' "owner" "t1",
                page,
                PageLayer.Team,
                [ TreeOp.RemoveNode(NodeId "a") ],
                None
            )
            |> run
            |> expectOk "team"
            |> ignore

            let receipt =
                rig.Store.ResetLayer(teamScope "t1", member' "owner" "t1", page, PageLayer.Team)
                |> run
                |> expectOk "reset"

            let folded =
                rig.Store.ReadFolded(teamScope "t1", member' "owner" "t1", page)
                |> run
                |> expectOk "fold"

            Expect.equal (Encoding.UTF8.GetString folded.Document) (bytesOf seedTree) "back to the seed"
            Expect.equal receipt.DocumentHash folded.ContentHash "the receipt names the document it left"

            match
                rig.Store.ReadLayer(teamScope "t1", member' "owner" "t1", page, PageLayer.Team)
                |> run
            with
            | Ok(Some layer) ->
                Expect.isEmpty layer.Records "the stream is empty"
                Expect.equal layer.Version 2 "history is kept in the earlier version"
            | other -> failtestf "expected the reset layer, got %A" other
        }

        test "an op outside the stored vocabulary and an empty save are refused" {
            let rig = seeded PageStoreOptions.defaults

            match
                rig.Store.AppendOps(
                    teamScope "t1",
                    admin "t1",
                    page,
                    PageLayer.Team,
                    [ TreeOp.ReplaceRoot seedTree ],
                    None
                )
                |> run
            with
            | Error(PageStoreError.OpOutsideVocabulary "ReplaceRoot") -> ()
            | other -> failtestf "expected OpOutsideVocabulary, got %A" other

            match
                rig.Store.AppendOps(teamScope "t1", admin "t1", page, PageLayer.Team, [], None)
                |> run
            with
            | Error PageStoreError.NoOps -> ()
            | other -> failtestf "expected NoOps, got %A" other
        }

        test "the anonymous scope holds no layers, and an unsafe page name is refused" {
            let rig = seeded PageStoreOptions.defaults
            let anon = AccessContexts.forSubject (AnonymousSession "s1")

            match rig.Store.ReadFolded(ResolvedScope.anonymous, anon, page) |> run with
            | Error(PageStoreError.ScopeRefused _) -> ()
            | other -> failtestf "expected ScopeRefused, got %A" other

            match
                rig.Store.ReadFolded(teamScope "t1", admin "t1", { page with Page = "../x" })
                |> run
            with
            | Error(PageStoreError.InvalidPageRef _) -> ()
            | other -> failtestf "expected InvalidPageRef, got %A" other
        }

        test "a stored layer's chain is verified on read: a tampered op is refused by name" {
            let rig = seeded PageStoreOptions.defaults

            rig.Store.AppendOps(
                teamScope "t1",
                member' "owner" "t1",
                page,
                PageLayer.Team,
                [ retitle "a" "Honest" ],
                None
            )
            |> run
            |> expectOk "team"
            |> ignore

            let objectId = "pages/trade/daily/team/t1"

            let meta, bytes =
                rig.Objects.Get("t1", objectId)
                |> run
                |> Result.defaultWith (fun e -> failtestf "%A" e)

            let tampered =
                Encoding.UTF8.GetString(bytes).Replace("Honest", "Forged")
                |> Encoding.UTF8.GetBytes

            rig.Objects.Save(
                "t1",
                objectId,
                tampered,
                meta.DataType,
                "intruder",
                meta.Metadata,
                VersioningPolicy.Versioned
            )
            |> run
            |> ignore

            match rig.Store.ReadFolded(teamScope "t1", member' "owner" "t1", page) |> run with
            | Error(PageStoreError.StoredLayerUnreadable(key, _)) ->
                Expect.equal key.Layer PageLayer.Team "the team layer named"
            | other -> failtestf "expected StoredLayerUnreadable, got %A" other
        }
    ]

// ── The permission document ────────────────────────────────────────────

let private documentTests =
    testList "the permission document's pages" [

        // Through the blob-backed store, so the bytes compared are the bytes
        // at rest.
        let blobName = "permissions/t1.json"

        let roundTrip (stored: string) : TeamPermissions * string =
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = PermissionStore(blobs) :> IPermissionStore

            blobs.Upload(ScopeKey.PlatformContainer, blobName, Encoding.UTF8.GetBytes stored)
            |> run
            |> ignore

            let doc =
                (store.GetTeamPermissions(TeamId "t1")
                 |> run
                 |> Result.defaultWith (PermissionStoreError.describe >> failtest))

            store.SetTeamPermissions(TeamId "t1", doc) |> run |> ignore

            match blobs.Download(ScopeKey.PlatformContainer, blobName) |> run with
            | Ok bytes -> doc, Encoding.UTF8.GetString bytes
            | Error e -> failtestf "download failed: %s" e

        test "a document without pages reads and writes back byte-identically" {
            let legacy =
                """{"defaults":{"m":["Read"]},"exposure":{},"grants":{},"hidden":[],"members":{}}"""

            let doc, written = roundTrip legacy
            Expect.isEmpty doc.Pages "no pages"
            Expect.equal written legacy "same bytes"
        }

        test "pages round-trip, and an unknown token grants nothing" {
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let store = PermissionStore(blobs) :> IPermissionStore

            let doc = {
                TeamPermissions.empty with
                    Pages = Map.ofList [ "u1", [ PageGrant.SaveTeam; PageGrant.SaveOwn ] ]
            }

            store.SetTeamPermissions(TeamId "t1", doc) |> run |> ignore

            Expect.equal
                ((store.GetTeamPermissions(TeamId "t1")
                  |> run
                  |> Result.defaultWith (PermissionStoreError.describe >> failtest)))
                    .Pages
                doc.Pages
                "round trip"

            let foreign, _ =
                roundTrip
                    """{"defaults":{},"members":{},"pages":{"u1":["save-everything","save-team"],"u2":["nope"]}}"""

            Expect.equal
                foreign.Pages
                (Map.ofList [ "u1", [ PageGrant.SaveTeam ] ])
                "unknown tokens dropped, never read as a grant"
        }
    ]

// ── The page route ───────────────────────────────────────

/// A request for `path` by `caller` in `scope`, over `store`.
let private getContext (store: IPageDocumentStore) (scope: ResolvedScope) (caller: AccessContext) (path: string) =
    let services = ServiceCollection()

    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IPageDocumentStore>(
        services,
        store
    )
    |> ignore

    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<AccessContext>(
        services,
        caller
    )
    |> ignore

    let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()

    ctx.RequestServices <-
        Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider
            services

    StorageScopeResolver.ScopeResolution.carry ctx scope
    ctx.Request.Method <- "GET"
    ctx.Request.Path <- Microsoft.AspNetCore.Http.PathString path
    ctx

/// GET `path` and answer the status and body the route wrote.
let private get (store: IPageDocumentStore) (scope: ResolvedScope) (caller: AccessContext) (path: string) =
    let ctx = getContext store scope caller path
    let body = new IO.MemoryStream()
    ctx.Response.Body <- body

    match
        (PageDocumentRoute.handler (fun c -> Threading.Tasks.Task.FromResult(Some c)) ctx).GetAwaiter().GetResult()
    with
    | None -> failtest "the route did not match the request"
    | Some _ -> ctx.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray())

let private memberOf (name: string) (v: JVal) : JVal =
    match v with
    | JObj members ->
        match members |> List.tryFind (fun (k, _) -> k = name) with
        | Some(_, m) -> m
        | None -> failtestf "no member '%s' in %A" name v
    | other -> failtestf "not an object: %A" other

let private readJson (text: string) : JVal =
    match Canonical.read text with
    | Ok v -> v
    | Error e -> failtestf "the answer is not JSON: %s" e.Message

let private routeTests =
    testList "the page route" [

        test "a reader is served the page folded for them, with the read-set saved with the layer that moved it" {
            let rig = seeded PageStoreOptions.defaults
            let teamSidecar = Encoding.UTF8.GetBytes """{"signed":"by the team's save"}"""

            rig.Store.AppendOps(
                teamScope "t1",
                member' "owner" "t1",
                page,
                PageLayer.Team,
                [ retitle "a" "Team revenue" ],
                Some teamSidecar
            )
            |> run
            |> expectOk "team save"
            |> ignore

            let reader = member' "alice" "t1"

            let status, body =
                get rig.Store (teamScope "t1") reader (PageDocumentRoute.path page)

            Expect.equal status 200 "served"

            let inProcess =
                rig.Store.ReadFolded(teamScope "t1", reader, page) |> run |> expectOk "read"

            Expect.equal body (PageDocumentRoute.encode inProcess) "the route serves the in-process fold"

            let served = readJson body

            Expect.equal
                (memberOf "document" served)
                (JStr(Encoding.UTF8.GetString inProcess.Document))
                "the folded document, verbatim"

            Expect.equal (memberOf "contentHash" served) (JStr inProcess.ContentHash) "and its content hash"
            Expect.equal (memberOf "sidecarLayer" served) (JStr "team") "the team's save moved the page"

            Expect.equal
                (memberOf "sidecar" served)
                (JStr(Convert.ToBase64String teamSidecar))
                "the read-set saved with it, verbatim"

            match memberOf "heads" served with
            | JObj heads -> Expect.equal (heads |> List.map fst) [ "platform"; "team" ] "one head per folded layer"
            | other -> failtestf "no heads: %A" other

            match Apply.apply (retitle "a" "Team revenue") seedTree with
            | Ok expected -> Expect.equal (bytesOf inProcess.Tree) (bytesOf expected) "folded for the reader's team"
            | Error e -> failtestf "%A" e
        }

        test "a reader outside the page's gate and an unknown page are refused by name" {
            let rig = seeded PageStoreOptions.defaults

            let status, body =
                get
                    rig.Store
                    ResolvedScope.anonymous
                    (AccessContexts.forSubject (AnonymousSession "visitor"))
                    (PageDocumentRoute.path page)

            Expect.equal status 403 "outside the gate"
            Expect.equal (readJson body |> memberOf "refused" |> memberOf "code") (JStr "scope-refused") "named"

            let status, body =
                get
                    rig.Store
                    (teamScope "t1")
                    (member' "alice" "t1")
                    (PageDocumentRoute.path { page with Page = "weekly" })

            Expect.equal status 404 "no such page"
            Expect.equal (readJson body |> memberOf "refused" |> memberOf "code") (JStr "not-seeded") "named"
        }

        test "the route is mounted by withPageDocumentStore, once" {
            let before = ServerApp.empty.Extensions.Handlers.Length

            let twice =
                ServerApp.empty
                |> PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults
                |> PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults

            Expect.equal twice.Extensions.Handlers.Length (before + 1) "one route, mounted once"
        }
    ]

// ── Who reads a stored page ────────────────────────────────────────────

/// A deployment serving its users and team members, composed as a stored
/// page composes it: the page store, then the page request resolvers over a
/// fact tier.
let private composedStoredPage () =
    {
        ServerApp.empty with
            Config = {
                ServerConfig.defaults with
                    Surfaces = Surfaces.team
                    Stores = {
                        ServerConfig.defaults.Stores with
                            FactStore = FeatureMode.Enabled
                    }
            }
    }
    |> PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults
    |> PresentationCompose.withPageRequests

/// The registry a host composed from `app` enforces: the config's bridge,
/// overlaid with what the app's modules declared, as `ComposeScopeResolver`
/// builds it.
let private registryOf (app: ServerApp) =
    SurfaceRequirementRegistry.fromServerConfig app.Config
    |> SurfaceRequirementRegistry.merge app.ModuleSurfaceDefaults app.RouteSurfaceOverrides

let private reader = PublicationReader "reader-1"

let private readerTests =
    testList "who reads a stored page" [

        test "a composed stored page's two routes run under the strict fallback" {
            let registry = registryOf (composedStoredPage ())

            Expect.equal
                (SurfaceRequirementRegistry.resolve registry "GET" (PageDocumentRoute.path page))
                SurfaceRequirement.userOrTeam
                "the page route: users and team members"

            Expect.equal
                (SurfaceRequirementRegistry.resolve registry "POST" PageRequestRoute.Path)
                SurfaceRequirement.userOrTeam
                "the page-request route: users and team members"
        }

        test "a publication reader is refused both routes, whatever requirement the path declares" {
            let readersOnly = {
                SurfaceRequirement.AcceptedSubjects = Set.ofList [ PublicationReaderKind ]
            }

            for requirement in
                [
                    SurfaceRequirement.userOrTeam
                    SurfaceRequirement.authenticated
                    SurfaceRequirement.public_
                    readersOnly
                ] do
                for admission in [ Auth.PrincipalAdmission.PublicationReader; Auth.PrincipalAdmission.Member ] do
                    Expect.equal
                        (SurfaceEnforcement.evaluateAdmitted reader admission requirement)
                        (Reject(403, "publication_reader_not_admitted", None))
                        (sprintf "refused under %A (admission %A)" requirement.AcceptedSubjects admission)
        }

        test "a publication reader holds no scope, and the page store holds no layer for a caller without one" {
            Expect.isNone (StorageScopeDerivation.tryKeyFromSubject reader) "no scope of its own"

            Expect.isTrue
                (StorageScopeResolver.ScopeResolution.forRequest (Microsoft.AspNetCore.Http.DefaultHttpContext()))
                    .IsAnonymous
                "a request with no scope stashed resolves the anonymous scope"

            let rig = seeded PageStoreOptions.defaults

            let status, body =
                get rig.Store ResolvedScope.anonymous (AccessContexts.forSubject reader) (PageDocumentRoute.path page)

            Expect.equal status 403 "refused"
            Expect.equal (readJson body |> memberOf "refused" |> memberOf "code") (JStr "scope-refused") "named"
        }

        test
            "a hand-composed host declares a requirement for one page's path through a module, and none for one page's requests" {
            let declared =
                composedStoredPage ()
                |> ServerApp.addModule (
                    ServerModule.create "Readers"
                    |> ServerModule.withRouteSurfaceRequirement
                        "GET"
                        (PageDocumentRoute.path page)
                        SurfaceRequirement.authenticated
                )

            let registry = registryOf declared

            Expect.equal
                (SurfaceRequirementRegistry.resolve registry "GET" (PageDocumentRoute.path page))
                SurfaceRequirement.authenticated
                "the declared page"

            Expect.equal
                (SurfaceRequirementRegistry.resolve
                    registry
                    "GET"
                    (PageDocumentRoute.path { page with Page = "weekly" }))
                SurfaceRequirement.userOrTeam
                "another page keeps the fallback"

            Expect.equal
                (SurfaceRequirementRegistry.resolve registry "POST" PageRequestRoute.Path)
                SurfaceRequirement.userOrTeam
                "one path answers every page's requests, so no declaration names one page's"
        }
    ]

// ── The start-time seed ────────────────────────────────────────────────

/// A logger that keeps what it was told, by level.
let private capturing () =
    let lines = ResizeArray<string * string>()

    let logger =
        { new ILogger with
            member _.Debug m = lines.Add(("debug", m))
            member _.Info m = lines.Add(("info", m))
            member _.Warn m = lines.Add(("warn", m))
            member _.Error(m, _) = lines.Add(("error", m))
        }

    lines, logger

/// Compose the page store and the seed step over `pages`.
let private seedingApp (pages: (PageRef * (unit -> PageSeed)) list) =
    ServerApp.empty
    |> PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults
    |> PageDocumentStoreCompose.withPageSeeds pages

/// One start of `app` over the rig's stores, as a host runs it: the
/// contributions' registrations over the rig's object store, permission
/// store and audit log, then every hosted service started. A fresh
/// container each time, so a second call is a second start of the same
/// deployment.
let private start (rig: Rig) (logger: ILogger) (app: ServerApp) : IServiceProvider =
    let services = ServiceCollection() :> IServiceCollection

    services
        .AddSingleton<IDataObjectStore>(rig.Objects)
        .AddSingleton<IPermissionStore>(rig.Permissions)
        .AddSingleton<IAuditLog>(rig.Audit)
        .AddSingleton<ILogger>(logger)
    |> ignore

    for contribution in app.Contributions do
        match contribution.Kind with
        | Service register -> register services |> ignore
        | Hosted hosted -> Hosting.register services hosted |> ignore
        | _ -> ()

    let provider = services.BuildServiceProvider() :> IServiceProvider

    for hosted in provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>() do
        hosted.StartAsync(Threading.CancellationToken.None).GetAwaiter().GetResult()

    provider

let private reportOf (provider: IServiceProvider) =
    provider.GetRequiredService<PageSeedReport>().Results

let private storedPlatform (rig: Rig) =
    rig.Store.ReadLayer(teamScope "t1", member' "alice" "t1", page, PageLayer.Platform)
    |> run
    |> expectOk "read the platform layer"
    |> Option.defaultWith (fun () -> failtest "the platform layer holds nothing")

let private allPlatformRows (rig: Rig) =
    rig.Audit.GetAuditTrail(AuditScope.shard platformTrail, None, None) |> run

let private changedTree = box "root" [ heading "title" "A new default" ]

let private refusedAtComposition (label: string) (compose: unit -> ServerApp) : CompositionRefusal =
    try
        compose () |> ignore
        failtestf "%s: composed" label
    with CompositionRefused refusal ->
        refusal

let private seedTests =
    testList "the start-time seed" [

        test "a first start seeds the declared page as the system actor, and the store serves it" {
            let rig = rig PageStoreOptions.defaults
            let _, logger = capturing ()

            let provider = start rig logger (seedingApp [ page, (fun () -> seedOf seedTree) ])

            match reportOf provider with
            | [ {
                    PageSeedResult.Page = p
                    Outcome = SeedOutcome.Seeded(1, hash)
                    OfferedSeedHash = offered
                } ] ->
                Expect.equal p page "the declared page"
                Expect.equal hash (PageLayers.digest (bytesOf seedTree)) "its canonical seed"
                Expect.equal offered hash "the offered hash is the written one"
            | other -> failtestf "expected one Seeded result, got %A" other

            let folded =
                rig.Store.ReadFolded(teamScope "t1", member' "alice" "t1", page)
                |> run
                |> expectOk "a reader's fold"

            Expect.equal (bytesOf folded.Tree) (bytesOf seedTree) "served from the store, with no request-path seed"

            match trail rig platformTrail "PageReseeded" with
            | [ PageReseeded p ] ->
                Expect.equal p.ActorId "system:page-seed-at-start" "the audit row names the system actor"
                Expect.equal p.PreviousSeedHash None "a first seed"
            | other -> failtestf "expected one PageReseeded row, got %A" other
        }

        test "a second start with the same seed writes nothing and records no audit row" {
            let rig = rig PageStoreOptions.defaults
            let app = seedingApp [ page, (fun () -> seedOf seedTree) ]
            start rig silentLogger app |> ignore

            let version = (storedPlatform rig).Version
            let rows = allPlatformRows rig |> List.length
            let lines, logger = capturing ()
            let second = start rig logger app

            match reportOf second with
            | [ {
                    PageSeedResult.Outcome = SeedOutcome.AlreadySeeded _
                } ] -> ()
            | other -> failtestf "expected AlreadySeeded, got %A" other

            Expect.equal (storedPlatform rig).Version version "no write"
            Expect.equal (allPlatformRows rig |> List.length) rows "no audit row"
            Expect.isEmpty (trail rig platformTrail "PageWriteRefused") "and no refusal"

            Expect.equal (lines |> Seq.filter (fun (level, _) -> level = "info") |> Seq.length) 1 "logged once, at info"
        }

        test "a start with a different seed reports the page diverged and leaves the stored seed" {
            let rig = rig PageStoreOptions.defaults

            start rig silentLogger (seedingApp [ page, (fun () -> seedOf seedTree) ])
            |> ignore

            let stored = storedPlatform rig
            let lines, logger = capturing ()

            let provider =
                start rig logger (seedingApp [ page, (fun () -> seedOf changedTree) ])

            let offered = PageLayers.digest (bytesOf changedTree)

            match reportOf provider with
            | [ {
                    PageSeedResult.Outcome = SeedOutcome.Diverged storedHash
                    OfferedSeedHash = o
                } ] ->
                Expect.equal (Some storedHash) stored.SeedHash "the stored seed's hash"
                Expect.equal o offered "and the offered one's"
            | other -> failtestf "expected Diverged, got %A" other

            Expect.equal (storedPlatform rig).SeedHash stored.SeedHash "the stored seed stands"
            Expect.equal (storedPlatform rig).Version stored.Version "nothing written"

            match lines |> Seq.filter (fun (level, _) -> level = "warn") |> List.ofSeq with
            | [ _, warning ] ->
                Expect.stringContains warning "trade/daily" "the warning names the page"
                Expect.stringContains warning (Option.get stored.SeedHash) "the stored hash"
                Expect.stringContains warning offered "and the offered one"
            | other -> failtestf "expected one warning, got %A" other
        }

        test "a detached page is left, and the start goes on" {
            let rig = seeded PageStoreOptions.defaults

            rig.Store.Detach(teamScope "t1", admin "t1", page)
            |> run
            |> expectOk "detach"
            |> ignore

            let stored = storedPlatform rig
            let lines, logger = capturing ()

            let provider =
                start rig logger (seedingApp [ page, (fun () -> seedOf changedTree) ])

            match reportOf provider with
            | [ {
                    PageSeedResult.Outcome = SeedOutcome.Detached _
                } ] -> ()
            | other -> failtestf "expected Detached, got %A" other

            Expect.equal (storedPlatform rig).SeedHash stored.SeedHash "the stored document stands"
            Expect.isTrue (storedPlatform rig).Detached "still detached"

            Expect.equal (lines |> Seq.filter (fun (level, _) -> level = "warn") |> Seq.length) 1 "logged as a warning"
        }

        test "a store refusal fails the start, naming the page" {
            let rig = rig PageStoreOptions.defaults

            let undecodable = {
                PageSeed.Document = Encoding.UTF8.GetBytes "not a tree"
                Sidecar = None
            }

            try
                start rig silentLogger (seedingApp [ page, (fun () -> undecodable) ]) |> ignore
                failtest "the start went on"
            with PageSeedRefused(p, error) as ex ->
                Expect.equal p page "the page"
                Expect.equal (PageStoreError.code error) "document-undecodable" "and the store's reason"
                Expect.stringContains ex.Message "trade/daily" "named in the message"
        }

        test "a stale write is offered once more, and reads what the other replica stored" {
            let attempts = ref 0

            let racing =
                { new IPageDocumentStore with
                    member _.Seed(_, _, _, _) = async {
                        attempts.Value <- attempts.Value + 1

                        return
                            if attempts.Value = 1 then
                                Error(PageStoreError.StaleWrite(0, 1))
                            else
                                Ok(SeedOutcome.AlreadySeeded "h")
                    }

                    member _.AppendOps(_, _, _, _, _, _) = failwith "unused"
                    member _.ReadLayer(_, _, _, _) = failwith "unused"
                    member _.ReadFolded(_, _, _) = failwith "unused"
                    member _.ResetLayer(_, _, _, _) = failwith "unused"
                    member _.Reseed(_, _, _, _) = failwith "unused"
                    member _.Detach(_, _, _) = failwith "unused"
                }

            let report = PageSeedReport()

            PageSeedAtStart.run racing silentLogger report [ page, (fun () -> seedOf seedTree) ]
            |> run

            Expect.equal attempts.Value 2 "offered twice"

            match report.Results with
            | [ {
                    PageSeedResult.Outcome = SeedOutcome.AlreadySeeded _
                } ] -> ()
            | other -> failtestf "expected AlreadySeeded, got %A" other
        }

        test "the step is refused at composition without the store, twice, or with a page named twice" {
            match
                refusedAtComposition "no store" (fun () ->
                    ServerApp.empty
                    |> PageDocumentStoreCompose.withPageSeeds [ page, (fun () -> seedOf seedTree) ])
            with
            | CompositionRefusal.MissingDependency(builder, service, _) ->
                Expect.equal builder "PageDocumentStoreCompose.withPageSeeds" "the step"
                Expect.equal service "IPageDocumentStore" "and the store it needs"
            | other -> failtestf "expected MissingDependency, got %A" other

            match
                refusedAtComposition "a page named twice" (fun () ->
                    seedingApp [ page, (fun () -> seedOf seedTree); page, (fun () -> seedOf changedTree) ])
            with
            | CompositionRefusal.InvalidDeclaration(_, reason) ->
                Expect.stringContains reason "trade/daily" "names the page"
            | other -> failtestf "expected InvalidDeclaration, got %A" other

            match
                refusedAtComposition "composed twice" (fun () ->
                    seedingApp [ page, (fun () -> seedOf seedTree) ]
                    |> PageDocumentStoreCompose.withPageSeeds [
                        { page with Page = "weekly" }, (fun () -> seedOf seedTree)
                    ])
            with
            | CompositionRefusal.InvalidDeclaration(_, reason) -> Expect.stringContains reason "composed twice" "named"
            | other -> failtestf "expected InvalidDeclaration, got %A" other
        }

        test "the system actor seeds and nothing wider; a look-alike context is an ordinary caller" {
            let rig = rig PageStoreOptions.defaults
            let seeder = PageSeedActor.context
            let scope = PageSeedActor.scope ()

            let refusedFor (act: string) (result: Result<'T, PageStoreError>) =
                match result with
                | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, PageLayer.Platform)) -> ()
                | other -> failtestf "%s: expected GrantMissing SavePlatform, got %A" act other

            rig.Store.Seed(scope, seeder, page, seedOf seedTree)
            |> run
            |> expectOk "the seeder seeds"
            |> ignore

            rig.Store.Reseed(scope, seeder, page, seedOf changedTree)
            |> run
            |> refusedFor "reseed"

            rig.Store.Detach(scope, seeder, page) |> run |> refusedFor "detach"

            rig.Store.AppendOps(scope, seeder, page, PageLayer.Platform, [ retitle "a" "x" ], None)
            |> run
            |> refusedFor "save"

            rig.Store.ResetLayer(scope, seeder, page, PageLayer.Platform)
            |> run
            |> refusedFor "reset"

            let lookAlike = AccessContext.system PageSeedActor.Name
            Expect.equal lookAlike seeder "equal in value"

            rig.Store.Seed(scope, lookAlike, { page with Page = "weekly" }, seedOf seedTree)
            |> run
            |> refusedFor "a look-alike's seed"

            Expect.equal (storedPlatform rig).SeedHash (Some(PageLayers.digest (bytesOf seedTree))) "the seed stands"

            Expect.equal (trail rig platformTrail "PageWriteRefused" |> List.length) 5 "every refusal is audited"
        }

        test "a platform grant naming the seeder's id widens the seeder by nothing" {
            let rig =
                seeded {
                    PageStoreOptions.defaults with
                        PlatformGrantTeam = Some "ops"
                }

            rig.Permissions.SetTeamPermissions(
                (TeamId "ops"),
                {
                    TeamPermissions.empty with
                        Pages = Map.ofList [ PageSeedActor.context.UserId, [ PageGrant.SavePlatform ] ]
                }
            )
            |> run
            |> ignore

            let scope = PageSeedActor.scope ()

            match rig.Store.Reseed(scope, PageSeedActor.context, page, seedOf changedTree) |> run with
            | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, PageLayer.Platform)) -> ()
            | other -> failtestf "the seeder re-seeded on a document's grant: %A" other

            match rig.Store.Detach(scope, PageSeedActor.context, page) |> run with
            | Error(PageStoreError.GrantMissing(PageGrant.SavePlatform, PageLayer.Platform)) -> ()
            | other -> failtestf "the seeder detached on a document's grant: %A" other
        }

        test "the platform-shard mint has one caller: the start-time seeder" {
            let src =
                Path.Combine(ToolUp.Platform.Tests.Contracts.ArchitectureFitness.repoRoot (), "src")

            let mint = "ResolvedScope." + "platformShard"
            let pruned = set [ "bin"; "obj"; "node_modules"; "output"; ".fable" ]

            let rec sources (dir: string) : string seq = seq {
                yield! Directory.EnumerateFiles(dir, "*.fs")

                for sub in Directory.EnumerateDirectories dir do
                    if not (pruned.Contains(Path.GetFileName sub)) then
                        yield! sources sub
            }

            let callers =
                sources src
                |> Seq.filter (fun path -> (File.ReadAllText path).Contains mint)
                |> Seq.map (fun path -> Path.GetRelativePath(src, path).Replace('\\', '/'))
                |> Seq.sort
                |> List.ofSeq

            Expect.equal
                callers
                [ "ToolUp.Platform.Server/Server/PageDocumentStore.fs" ]
                "a second caller is a second place the platform shard is minted"
        }
    ]

[<Tests>]
let tests =
    testList "Page store and layer fold" [
        foldTests
        inverseTests
        storeTests
        documentTests
        routeTests
        readerTests
        seedTests
    ]