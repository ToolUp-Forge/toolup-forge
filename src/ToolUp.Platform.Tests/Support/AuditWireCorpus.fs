// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.AuditWireCorpus

open System
open System.IO
open System.Text.Json
open ToolUp.Platform

// The stored rows every audit kind is held to, and the kinds a companion family
// declares from an assembly the core pack does not reference. The core pack
// checks that every kind has one registrant and that its rows decode; the
// companion's own pack checks its typed codec against the same rows.

let private corpusDir () =
    let rec up (dir: DirectoryInfo) =
        match dir with
        | null -> failwith "the audit wire corpus was not found above the test assembly"
        | dir ->
            let candidate =
                Path.Combine(dir.FullName, "src", "ToolUp.Platform.Tests", "fixtures", "audit-wire-corpus")

            if Directory.Exists candidate then
                candidate
            else
                up dir.Parent

    up (DirectoryInfo AppContext.BaseDirectory)

type CorpusSample = {
    Row: string
    RowWithActor: string
    Archive: string
}

/// Every fixture: its kind and its samples, exactly as stored.
let corpus () : (string * CorpusSample list) list =
    Directory.GetFiles(corpusDir (), "*.json")
    |> Array.sort
    |> Array.map (fun path ->
        use doc = JsonDocument.Parse(File.ReadAllText path)
        let root = doc.RootElement

        let samples =
            root.GetProperty("samples").EnumerateArray()
            |> Seq.map (fun s -> {
                Row = s.GetProperty("row").GetString()
                RowWithActor = s.GetProperty("rowWithActor").GetString()
                Archive = s.GetProperty("archive").GetString()
            })
            |> List.ofSeq

        root.GetProperty("kind").GetString(), samples)
    |> List.ofArray

/// The kinds the passkey companion declares through its `AuditEventFamily`.
let passkeyRegistration: AuditEventRegistration =
    let registrant = "ToolUp.AuthProviders.Passkey"

    {
        Registrant = registrant
        Kinds =
            [ "PasskeyCredentialRegistered"; "PasskeyCredentialRemoved" ]
            |> List.map (fun kind -> {
                Kind = kind
                Registrant = registrant
                Severity = None
            })
    }