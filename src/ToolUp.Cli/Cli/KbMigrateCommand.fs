// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// `toolup kb migrate` — move a deployment's Knowledge Base documents,
/// version ledgers, narratives, and optional split-Postgres RAG chunks
/// (`toolup_rag_chunks` + `toolup_rag_fulltext`) into
/// `ToolUp.KnowledgeStores.Postgres`, preserving raw binary originals in
/// `IBlobStorage`, sizing `maintenance_work_mem` ahead of post-`COPY` HNSW
/// construction, verifying counts/hashes/citations, and emitting an audit
/// record.
///
/// The migration needs Npgsql, the knowledge-base tier, and the deployment's
/// composed storage backend and secrets, none of which this dependency-free
/// CLI carries. Like `toolup facts migrate` and `toolup describe`, this verb
/// runs the deployment's composition root in `--operator-task kb-migrate`
/// startup mode without binding a listener, reading credentials exclusively
/// from environment variables or the composed secret store.
module ToolUp.Cli.KbMigrateCommand

open System
open System.IO
open ToolUp.Cli.Dispatch

/// The operator task the composition root runs for a Knowledge Base migration.
[<Literal>]
let TaskName = "kb-migrate"

let private forbiddenCredentialFlags =
    set [
        "--connection"
        "--connection-string"
        "--pg-connection"
        "--postgres-connection"
        "--storage-connection"
        "--password"
        "--secret"
        "--api-key"
        "--token"
    ]

/// Where the composition root is, and what to forward to its `kb-migrate` task.
type Options = {
    /// `dotnet run --project <path>` (`Choice1Of2`) or `dotnet <dll>` (`Choice2Of2`).
    Root: Choice<string, string>
    /// Seconds to wait for the composition root to exit.
    TimeoutSeconds: int
    /// Arguments forwarded verbatim to the `kb-migrate` operator task.
    TaskArgs: string list
}

/// Default options: project in the current directory, 1-hour timeout, no task args.
let defaultOptions: Options = {
    Root = Choice1Of2 "."
    TimeoutSeconds = 3600
    TaskArgs = []
}

/// Parse the tokens after `kb migrate`. `--project`, `--dll`, and `--timeout`
/// belong to this verb; connection strings and credentials are explicitly
/// refused on CLI flags; every other token is forwarded to `kb-migrate`.
let parse (args: string list) : Result<Options, string> =
    let isForbiddenFlag (token: string) =
        let lower = token.ToLowerInvariant()

        let key =
            match lower.IndexOf '=' with
            | i when i > 0 -> lower.Substring(0, i)
            | _ -> lower

        forbiddenCredentialFlags.Contains key

    let rec go (roots: Choice<string, string> list) (opts: Options) (task: string list) (rest: string list) =
        match rest with
        | [] ->
            let opts = { opts with TaskArgs = List.rev task }

            match roots with
            | _ :: _ :: _ -> Error "name at most one of --project and --dll"
            | roots ->
                Ok {
                    opts with
                        Root = roots |> List.tryHead |> Option.defaultValue opts.Root
                }
        | token :: _ when isForbiddenFlag token ->
            Error(
                sprintf
                    "refusing '%s': connection strings and credentials are never accepted on CLI flags; supply them exclusively via environment variables or the deployment's composed secret store"
                    token
            )
        | "--project" :: path :: tail -> go (Choice1Of2 path :: roots) opts task tail
        | "--dll" :: path :: tail -> go (Choice2Of2 path :: roots) opts task tail
        | "--timeout" :: seconds :: tail ->
            match Int32.TryParse seconds with
            | true, n when n > 0 && n <= Int32.MaxValue / 1000 -> go roots { opts with TimeoutSeconds = n } task tail
            | _ -> Error(sprintf "--timeout takes a positive number of seconds, not '%s'" seconds)
        | [ ("--project" | "--dll" | "--timeout") as flag ] -> Error(sprintf "%s needs a value" flag)
        | token :: tail -> go roots opts (token :: task) tail

    match go [] defaultOptions [] args with
    | Ok opts when not (opts.TaskArgs |> List.exists (fun a -> a = "--scope" || a = "--all-scopes")) ->
        Error "name a scope (--scope <id>) or pass --all-scopes"
    | result -> result

/// Command line that runs the composition root's `kb-migrate` operator task,
/// writing its report to `outFile`.
let invocation (opts: Options) (outFile: string) : string * string list =
    let taskArgs =
        [ "--operator-task-out"; outFile; "--operator-task"; TaskName ] @ opts.TaskArgs

    match opts.Root with
    | Choice2Of2 dll -> "dotnet", dll :: taskArgs
    | Choice1Of2 project -> "dotnet", [ "run"; "--project"; project; "--no-launch-profile"; "--" ] @ taskArgs

/// Execute `kb-migrate` via `runner`, print the report to `out`, remove the
/// temporary output file, and return the task's exit code.
let run (runner: DescribeCommand.ProcessRunner) (out: TextWriter) (opts: Options) : int =
    let outFile =
        Path.Combine(Path.GetTempPath(), sprintf "toolup-kb-migrate-%s.txt" (Guid.NewGuid().ToString "N"))

    let fileName, args = invocation opts outFile

    try
        match runner fileName args opts.TimeoutSeconds with
        | None ->
            eprintfn
                "kb migrate: the composition root did not exit within %d s. A migration that is still copying resumes after its last committed chunk page when run again."
                opts.TimeoutSeconds

            ExitRuntimeError
        | Some code when File.Exists outFile ->
            out.Write(File.ReadAllText outFile)
            out.Flush()
            code
        | Some code ->
            eprintfn
                "kb migrate: the composition root exited %d without a report. Ensure the composition root composes ToolUp.KnowledgeStores.Postgres (KnowledgeStoresCompose.withPostgresKnowledgeStackServices and KnowledgeStoreMigrationCompose.withKbMigrateTask) and supports --operator-task startup mode."
                code

            if code = ExitOk then ExitRuntimeError else code
    finally
        if File.Exists outFile then
            File.Delete outFile

/// Usage and help lines printed for `toolup kb migrate --help`.
let help = [
    "Usage: toolup kb migrate [--project <path> | --dll <path>] [--timeout <seconds>]"
    "                         (--scope <id>... | --all-scopes) [--dry-run | --verify]"
    "                         [--max-scope-chunks <n>] [--skip-legacy-tables] [--skip-narratives]"
    "                         [--no-hnsw-rebuild] [--maintenance-work-mem-mb <n>]"
    ""
    "Migrate Knowledge Base documents, versions, narratives, and optional split-Postgres"
    "RAG chunks (toolup_rag_chunks / toolup_rag_fulltext) into ToolUp.KnowledgeStores.Postgres"
    "with zero re-embedding API calls, leaving raw binary originals in IBlobStorage."
    ""
    "Runs the deployment's composition root in --operator-task kb-migrate startup mode"
    "without binding a listener. Storage and PostgreSQL credentials are read exclusively"
    "from environment variables or the composed secret store — never from CLI flags."
    "Stop ingestion writers before migrating."
    ""
    "  --scope <id>                   A scope to migrate; repeatable."
    "  --all-scopes                   Every scope the composition enumerates."
    "  --dry-run                      Read source and report maintenance_work_mem posture; write nothing."
    "  --verify                       Compare target tables against source; write nothing."
    "  --max-scope-chunks <n>         Raise the per-scope chunk bound (default 300,000)."
    "  --skip-legacy-tables           Do not read split toolup_rag_chunks / toolup_rag_fulltext tables."
    "  --skip-narratives              Do not migrate blob narratives from PersistentNarrativeStore."
    "  --no-hnsw-rebuild              Keep existing HNSW index in place during COPY."
    "  --maintenance-work-mem-mb <n>  Set session maintenance_work_mem (MB) before post-COPY HNSW build."
    "  --timeout <seconds>            How long to wait for the composition root (default 3600)."
    ""
    "Prints per-scope document, version, narrative, chunk, and citation counts,"
    "maintenance_work_mem sizing posture, differential verification verdict (naming any"
    "differing document, version, narrative, chunk, or citation ID), and audit record ID."
    "Exit code: 0 when every scope verified (or would migrate under --dry-run);"
    "1 on any verification mismatch, source refusal, or copy error; 2 on usage error."
]

/// Registered `toolup kb migrate` command descriptor.
let command = {
    Path = [ "kb"; "migrate" ]
    Summary = "Migrate blob KB catalog/narratives and split-Postgres RAG chunks into Postgres."
    Help = help
    Run =
        fun args ->
            match parse args with
            | Error e ->
                eprintfn "kb migrate: %s" e
                eprintfn "Run 'toolup kb migrate --help' for usage."
                ExitUsage
            | Ok opts -> run DescribeCommand.processRunner Console.Out opts
}