// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The text of the instants the client pages print, as Fable prints it.
/// Each value is built from the other kind of time, so the cases read the
/// same in every time zone.
module ToolUp.AI.Client.Tests.DateTextTests

open System
open ToolUp.Offline.Client
open ToolUp.AI.Client.Tests.NodeTest

let tests =
    testList "Date text" [
        testCase "the webhook page writes an instant in UTC with a trailing Z" (fun () ->
            let utc = DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)

            Expect.equal (WebhookAdminUI.instantText utc) "2026-01-02 03:04:05Z" "a UTC instant"
            Expect.equal (WebhookAdminUI.instantText (utc.ToLocalTime())) "2026-01-02 03:04:05Z" "converted to UTC")

        testCase "the offline conflict card writes the edit time in local time" (fun () ->
            let local = DateTimeOffset(DateTime(2026, 1, 2, 15, 4, 5, DateTimeKind.Local))

            Expect.equal (OfflineConflictResolver.queuedAtText local) "2026-01-02 15:04" "a local instant"

            Expect.equal
                (OfflineConflictResolver.queuedAtText (local.ToUniversalTime()))
                "2026-01-02 15:04"
                "converted to local time")
    ]