// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Contracts.IAudienceDirectoryContract

open Expecto
open ToolUp.Platform

// ─── IAudienceDirectory conformance pack ─────────────────────────────
//
// The portable contract any audience directory must satisfy: the users of
// the named groups who have an address, each once; the membership as it is
// at the read, never a remembered one; and an error, never a partial or
// empty answer, when the directory cannot say who the members are. A
// subscription addressed to an audience sends to exactly what this returns,
// so an answer that is wrong in silence is a report sent to the wrong
// people.

/// What a binding's backend holds at one moment: each group's users, as
/// (user id, address), a blank address being a user the directory holds no
/// mailbox for. An `Unreadable` directory refuses every read.
type DirectoryState = {
    Groups: Map<string, (string * string) list>
    Unreadable: bool
}

let private holding (groups: (string * (string * string) list) list) = {
    Groups = Map.ofList groups
    Unreadable = false
}

let private read (directory: IAudienceDirectory) (groups: string list) =
    directory.GroupMembers groups |> Async.RunSynchronously

let private pairs (members: AudienceMember list) =
    members |> List.map (fun m -> m.UserId, m.Email) |> List.sort

/// `factory` builds the implementation over a backend that serves `state ()`
/// at each request it receives, so a test can change the directory between
/// two reads.
let tests (name: string) (factory: (unit -> DirectoryState) -> IAudienceDirectory) =
    testList $"{name} — IAudienceDirectory contract" [
        test "GroupMembers returns each user of the named groups who has an address, once" {
            let state =
                holding [
                    "board", [ "u1", "ann@example.com"; "u2", "" ]
                    "chairs", [ "u1", "ann@example.com"; "u3", "dan@example.com" ]
                    "staff", [ "u4", "eve@example.com" ]
                ]

            match read (factory (fun () -> state)) [ "board"; "chairs" ] with
            | Ok members ->
                Expect.equal
                    (pairs members)
                    [ "u1", "ann@example.com"; "u3", "dan@example.com" ]
                    "the named groups only; a user with no address is not a reader; a user in two groups once"
            | Error e -> failtestf "expected the members, got %s" e
        }

        test "GroupMembers of no group is no member" {
            match read (factory (fun () -> holding [ "board", [ "u1", "ann@example.com" ] ])) [] with
            | Ok members -> Expect.isEmpty members "no group, no members"
            | Error e -> failtestf "expected no members, got %s" e
        }

        test "GroupMembers reads the membership as it is at each call" {
            let mutable state = holding [ "board", [ "u1", "ann@example.com" ] ]
            let directory = factory (fun () -> state)

            let first = read directory [ "board" ]
            state <- holding [ "board", [ "u3", "dan@example.com" ] ]
            let second = read directory [ "board" ]

            Expect.equal (Result.map pairs first) (Ok [ "u1", "ann@example.com" ]) "the first read"

            Expect.equal
                (Result.map pairs second)
                (Ok [ "u3", "dan@example.com" ])
                "a member removed is gone and one added is present at the next read: nothing is remembered"
        }

        test "GroupMembers of a directory that cannot be read is an error, never an audience" {
            let state = {
                holding [ "board", [ "u1", "ann@example.com" ] ] with
                    Unreadable = true
            }

            match read (factory (fun () -> state)) [ "board" ] with
            | Error reason -> Expect.isNotEmpty reason "the error says why"
            | Ok members -> failtestf "an unreadable directory must not answer, got %A" members
        }

        test "GroupMembers of a group the directory does not hold is an error, never an empty audience" {
            match read (factory (fun () -> holding [ "board", [ "u1", "ann@example.com" ] ])) [ "board"; "gone" ] with
            | Error reason -> Expect.isNotEmpty reason "the error says why"
            | Ok members -> failtestf "a group the directory does not hold must not read as members, got %A" members
        }
    ]