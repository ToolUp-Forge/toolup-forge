// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Build.Tests.PackTempRootTests

open System.IO
open Expecto
open ToolUp.Platform.Build
open ToolUp.Platform.Testing

// ─── A pack run beside others: its own temp root, then surfaced ───────
//
// `VerifyAll` gives each pack it runs beside others a temp root of its own
// under the run's, and afterwards moves what the pack left there up into
// the run's temp root for the temp census. Two things went wrong with the
// first shape of it, and each case below pins one of them down.

let private write (path: string) (text: string) =
    Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
    File.WriteAllText(path, text)

let tests =
    testList "VerifyAll — a pack's own temp root" [
        // A consumer build that restores packages into a fixture directory
        // writes paths within a few characters of the Windows path limit
        // under the run's temp root alone; a per-pack segment as long as a
        // name and a hash pushed them over it (MSB3030, "could not copy").
        test "lengthens every path under it by three characters at most, and is new and empty" {
            use run = TempDir.create "pack-temp-root"

            let roots = [ for _ in 1..40 -> TestPackHost.packTempRoot run.Path ]

            for root in roots do
                Expect.equal
                    (Path.GetDirectoryName root)
                    (run.Path.TrimEnd(Path.DirectorySeparatorChar))
                    "directly under the run's temp root"

                Expect.isLessThanOrEqual
                    (Path.GetFileName root).Length
                    2
                    "a name of two characters at most (plus its separator)"

                Expect.isEmpty (Directory.GetFileSystemEntries root) "empty"

            Expect.equal (List.distinct roots).Length roots.Length "a new root for every pack"
        }

        test "skips a name already taken in the run's temp root" {
            use run = TempDir.create "pack-temp-root"
            let first = TestPackHost.packTempRoot run.Path
            let digits = "0123456789abcdefghijklmnopqrstuvwxyz"

            let rec name (k: int) =
                if k < 36 then
                    string (digits[k])
                else
                    name (k / 36) + string (digits[k % 36])

            let count =
                Path.GetFileName first |> Seq.fold (fun acc c -> acc * 36 + digits.IndexOf c) 0

            // The next two names the count would hand out are already taken:
            // one by a directory holding a file, one by a file.
            write (Path.Combine(run.Path, name (count + 1), "left.txt")) "x"
            write (Path.Combine(run.Path, name (count + 2))) "x"

            let second = TestPackHost.packTempRoot run.Path
            Expect.equal (Path.GetFileName second) (name (count + 3)) "the first name nothing holds"
            Expect.isEmpty (Directory.GetFileSystemEntries second) "empty"
        }

        // Every pack that restores leaves NuGet's fixed `NuGetScratch`; the
        // second one surfaced found the name taken, and a green pack went red.
        test "merges a directory whose name is already taken, so two restoring packs both surface" {
            use run = TempDir.create "pack-temp-root"
            let one = TestPackHost.packTempRoot run.Path
            let two = TestPackHost.packTempRoot run.Path
            write (Path.Combine(one, "NuGetScratch", "a", "lock")) "one"
            write (Path.Combine(two, "NuGetScratch", "a", "lock")) "two"
            write (Path.Combine(two, "NuGetScratch", "b", "lock")) "two"
            write (Path.Combine(two, "toolup-fixture-0123456789abcdef0123456789abcdef", "f")) "left"

            Expect.isEmpty (TestPackHost.surface one run.Path) "the first surfaces"
            Expect.isEmpty (TestPackHost.surface two run.Path) "the second surfaces into the same name"

            Expect.isFalse (Directory.Exists one) "the first root is removed"
            Expect.isFalse (Directory.Exists two) "the second root is removed"

            Expect.isTrue
                (File.Exists(Path.Combine(run.Path, "NuGetScratch", "b", "lock")))
                "the merge keeps what only the second held"

            Expect.equal
                (File.ReadAllText(Path.Combine(run.Path, "NuGetScratch", "a", "lock")))
                "one"
                "a file already there stands for the one dropped"

            Expect.isTrue
                (Directory.Exists(Path.Combine(run.Path, "toolup-fixture-0123456789abcdef0123456789abcdef")))
                "a fixture directory reaches the run's temp root, where the census reads it"
        }

        // A browser's profile was listed, then removed by the browser's own
        // clean-up before its turn came, and a green pack went red.
        test "an entry removed after it was listed is not a failure" {
            use run = TempDir.create "pack-temp-root"
            let root = TestPackHost.packTempRoot run.Path
            write (Path.Combine(root, "file")) "x"
            write (Path.Combine(root, "directory", "f")) "x"
            let listed = List.ofArray (Directory.GetFileSystemEntries root)
            Expect.hasLength listed 2 "a file and a directory were listed"
            File.Delete(Path.Combine(root, "file"))
            Directory.Delete(Path.Combine(root, "directory"), true)

            for entry in listed do
                Expect.isEmpty
                    (TestPackHost.place entry (Path.Combine(run.Path, Path.GetFileName entry)) 1)
                    "nothing is left to surface"
        }

        test "an entry that is there and cannot be moved is reported, with the reason" {
            use run = TempDir.create "pack-temp-root"
            let root = TestPackHost.packTempRoot run.Path
            write (Path.Combine(root, "file")) "x"
            write (Path.Combine(root, "directory", "f")) "x"

            // Neither can move into a directory that does not exist, on any system.
            let failures = TestPackHost.surface root (Path.Combine(run.Path, "absent"))
            Expect.hasLength failures 2 "both"

            for name in [ "file"; "directory" ] do
                let entry = Path.Combine(root, name)

                let failure =
                    Expect.wantSome
                        (failures
                         |> List.tryFind (fun f -> f.StartsWith(entry + " could not be surfaced to ")))
                        "the entry is named"

                Expect.stringContains failure "Could not find a part of the path" "with the reason"
                Expect.isTrue (File.Exists entry || Directory.Exists entry) "and is left where it was"
        }
    ]