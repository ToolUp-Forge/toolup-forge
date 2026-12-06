// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Graph.Neo4jConformanceTests

open System
open Expecto
open Neo4j.Driver
open ToolUp.Graph
open ToolUp.Graph.Neo4j
open ToolUp.Platform.Tests.Contracts

// ─── Phase 68b — ToolUp.Graph.Neo4j conformance + translation unit pack ───────
//
// Two layers:
//
// 1. `pureTests` (ALWAYS ON) — the Cypher-translation + session-scope logic is
//    pure, so it is covered on a fresh checkout with no live server: value
//    mapping (PropertyValue ⇄ Bolt), the property-partition scope guard,
//    database-name derivation (build-once/read-per-call seam), label escaping,
//    and transient-fault classification.
//
// 2. `liveTests` (ENV-GATED) — binds the shared `IGraphStoreContract` pack to a
//    real Neo4j when `TOOLUP_TEST_NEO4J_URI` (+ `_USER` / `_PASSWORD`) is set;
//    unset (the fresh-checkout default) → a single skipped case, never Failed
//    (mirrors the Postgres / Timescale env-gated companions). Docker is not
//    required — point it at any running Neo4j (Community works via the
//    property-partition mode used here). The live arm runs `PropertyPartition`
//    isolation over the default database so it exercises the scope guard and
//    the `_scope` partition on a single-database server.

// ── Pure unit pack — always on ───────────────────────────────────────

let private roundTripsScalar (v: PropertyValue) =
    CypherTranslation.toNeo4j v |> CypherTranslation.ofNeo4jScalar

let pureTests =
    testList "Phase 68b — Neo4j translation (pure)" [

        testCase "PropertyValue ⇄ Bolt round-trips at the precision floor (rule 6)"
        <| fun _ ->
            Expect.equal (roundTripsScalar (PString "hi")) (Some(PString "hi")) "string"
            Expect.equal (roundTripsScalar (PBool true)) (Some(PBool true)) "bool"
            Expect.equal (roundTripsScalar (PInt 9007199254740993L)) (Some(PInt 9007199254740993L)) "int64 beyond 2^53"
            Expect.equal (roundTripsScalar (PFloat 3.14159265358979)) (Some(PFloat 3.14159265358979)) "float"
            let dt = DateTime(2026, 7, 23, 10, 30, 0, DateTimeKind.Utc)
            Expect.equal (roundTripsScalar (PDateTime dt)) (Some(PDateTime dt)) "datetime"

        testCase "ofNeo4jScalar widens Bolt Int32 / single into the int64 / float floor"
        <| fun _ ->
            Expect.equal (CypherTranslation.ofNeo4jScalar (box 42)) (Some(PInt 42L)) "int32 → PInt"
            Expect.equal (CypherTranslation.ofNeo4jScalar (box 1.5f)) (Some(PFloat 1.5)) "single → PFloat"
            Expect.equal (CypherTranslation.ofNeo4jScalar null) None "null → None"

        testCase "nodePropertyMap stamps _id, and _scope only under property-partition"
        <| fun _ ->
            let n = {
                Id = NodeId "acct-1"
                Labels = set [ "Account" ]
                Properties = Map.ofList [ "owner", PString "alice" ]
            }

            let noScope = CypherTranslation.nodePropertyMap None n
            Expect.equal (noScope.[CypherTranslation.IdKey]) (box "acct-1") "id stamped"
            Expect.isFalse (noScope.ContainsKey CypherTranslation.ScopeKey) "no _scope in multi-db mode"
            Expect.equal (noScope.["owner"]) (box "alice") "user property carried"

            let scoped = CypherTranslation.nodePropertyMap (Some "team-a") n
            Expect.equal (scoped.[CypherTranslation.ScopeKey]) (box "team-a") "_scope stamped in partition mode"

        testCase "edgePropertyMap carries endpoints as _from / _to for value-model round-trip"
        <| fun _ ->
            let e = {
                Id = EdgeId "e1"
                Label = "KNOWS"
                From = NodeId "p1"
                To = NodeId "p2"
                Properties = Map.empty
            }

            let m = CypherTranslation.edgePropertyMap None e
            Expect.equal (m.[CypherTranslation.IdKey]) (box "e1") "edge id"
            Expect.equal (m.["_from"]) (box "p1") "from endpoint"
            Expect.equal (m.["_to"]) (box "p2") "to endpoint"

        testCase "escapeIdent / labelSuffix backtick-escape identifiers"
        <| fun _ ->
            Expect.equal (CypherTranslation.escapeIdent "Person") "`Person`" "plain label"
            Expect.equal (CypherTranslation.escapeIdent "a`b") "`a``b`" "internal backtick doubled"
            Expect.equal (CypherTranslation.labelSuffix (set [ "Person" ])) ":`Person`" "single label suffix"
            Expect.equal (CypherTranslation.labelSuffix Set.empty) "" "no labels → empty suffix"

        testList "property-partition scope guard (injectScopeGuard)" [

            testCase "injects _scope into a bare node pattern"
            <| fun _ ->
                let out = CypherTranslation.injectScopeGuard "MATCH (n) RETURN n"
                Expect.stringContains out "_scope: $__scope" "scope predicate injected"
                Expect.stringContains out "(n {_scope: $__scope})" "bare pattern gets a prop map"

            testCase "merges into an existing inline property map"
            <| fun _ ->
                let out =
                    CypherTranslation.injectScopeGuard "MATCH (n:Person {city: 'London'}) RETURN n"

                Expect.stringContains out "_scope: $__scope" "scope merged"
                Expect.stringContains out "city: 'London'" "original inline prop preserved"

            testCase "scopes both node patterns of a relationship pattern, leaving the relationship untouched"
            <| fun _ ->
                let out =
                    CypherTranslation.injectScopeGuard "MATCH (a:Person)-[:KNOWS]->(b:Person) RETURN a"

                Expect.stringContains out "(a:Person {_scope: $__scope})" "left node scoped"
                Expect.stringContains out "(b:Person {_scope: $__scope})" "right node scoped"
                Expect.stringContains out "-[:KNOWS]->" "relationship pattern untouched"

            testCase "does NOT rewrite a function call (parens preceded by an identifier)"
            <| fun _ ->
                let out = CypherTranslation.injectScopeGuard "MATCH (n:Person) RETURN count(n)"
                Expect.stringContains out "count(n)" "count(n) not rewritten as a node pattern"
                Expect.stringContains out "(n:Person {_scope: $__scope})" "the actual node pattern is scoped"

            testCase "scopes a node pattern whose property map holds a function call"
            <| fun _ ->
                let out = CypherTranslation.injectScopeGuard "MATCH (n:Doc {d: date($x)}) RETURN n"

                Expect.equal
                    out
                    "MATCH (n:Doc {_scope: $__scope, d: date($x)}) RETURN n"
                    "the map is scoped, the call kept"

            testCase "scopes a node pattern written against its keyword"
            <| fun _ ->
                let out = CypherTranslation.injectScopeGuard "MATCH(n) RETURN n"
                Expect.equal out "MATCH(n {_scope: $__scope}) RETURN n" "MATCH(n) is a node pattern, not a call"

            testCase "refuses a query that names the reserved scope key"
            <| fun _ ->
                for text in
                    [
                        "MATCH (n {_scope: toString('victim')}) RETURN n"
                        "MATCH (n {_scope: 'victim'}) RETURN n"
                        "MATCH (n) WHERE n.`_scope` = 'victim' RETURN n"
                        "MATCH (n) SET n._scope = 'victim'"
                    ] do
                    Expect.throwsT<CypherScopeGuardException>
                        (fun () -> CypherTranslation.injectScopeGuard text |> ignore)
                        $"refused: {text}"

            testCase "refuses what it cannot scope: a parameter map, a procedure, a dynamic property write"
            <| fun _ ->
                for text in
                    [
                        "MATCH (n $props) RETURN n"
                        "CALL db.index.fulltext.queryNodes('idx', 'x') YIELD node RETURN node"
                        "MATCH (n) SET n[$key] = 'victim'"
                    ] do
                    Expect.throwsT<CypherScopeGuardException>
                        (fun () -> CypherTranslation.injectScopeGuard text |> ignore)
                        $"refused: {text}"

            testCase "leaves string literals and parenthesised expressions alone"
            <| fun _ ->
                let out =
                    CypherTranslation.injectScopeGuard "MATCH (n {name: 'a (b) c'}) WHERE (n.age > 3) RETURN n"

                Expect.equal
                    out
                    "MATCH (n {_scope: $__scope, name: 'a (b) c'}) WHERE (n.age > 3) RETURN n"
                    "only the node pattern is rewritten"
        ]

        testList "database-name derivation (build-once/read-per-call seam)" [

            testCase "is a valid Neo4j database name (letter-initial, [a-z0-9-], ≤63)"
            <| fun _ ->
                let db = SessionScope.databaseName "tenant" "Team-A/42:weird"
                Expect.isTrue (db.Length >= 3 && db.Length <= 63) "length within 3..63"
                Expect.isTrue (Char.IsLetter db.[0]) "starts with a letter"

                Expect.isTrue
                    (db
                     |> Seq.forall (fun c -> (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c = '-'))
                    "only lowercase alphanumerics + dash"

            testCase "is deterministic and distinct for distinct scopes"
            <| fun _ ->
                let a1 = SessionScope.databaseName "tenant" "team-a"
                let a2 = SessionScope.databaseName "tenant" "team-a"
                let b = SessionScope.databaseName "tenant" "team-b"
                Expect.equal a1 a2 "same scope → same database (deterministic)"
                Expect.notEqual a1 b "distinct scopes → distinct databases"
        ]

        testList "error classification (GP 12 rule 3)" [

            testCase "classifyError folds an unrecognised exception to StorageFailure (retry channel is data)"
            <| fun _ ->
                match CypherTranslation.classifyError (Exception "boom") with
                | StorageFailure msg -> Expect.stringContains msg "boom" "message carried"
                | other -> failtestf "expected StorageFailure, got %A" other

            // ── The two Phase 752 defects, pinned negatively ────────
            //
            // Both were found by the FIRST-EVER live Neo4j run, and both are
            // twins of defects Phase 607 found and fixed in the AGE binding.
            // They are pinned here, in the always-on pack, so neither can
            // return silently on a machine with no server.

            testCase "an AggregateException is unwrapped before classification"
            <| fun _ ->
                // The store reaches the driver through Async.AwaitTask, which
                // wraps a faulted task. Unwrapped, EVERY arm fell through to
                // StorageFailure and the whole classification was dead code.
                let inner = ServiceUnavailableException "leader unavailable"
                let wrapped = AggregateException("One or more errors occurred.", inner) :> exn

                match CypherTranslation.classifyError wrapped with
                | TransientFailure msg -> Expect.stringContains msg "leader unavailable" "inner message carried"
                | other ->
                    failtestf "expected the wrapped transient fault to classify as TransientFailure, got %A" other

            testCase "the whole Neo.ClientError.Statement family is a malformed query, not just SyntaxError"
            <| fun _ ->
                // Matching only "SyntaxError" is what made a missing parameter —
                // the exact case the conformance pack asserts — read as a
                // StorageFailure against a live server.
                Expect.isTrue
                    (CypherTranslation.isMalformedStatementCode "Neo.ClientError.Statement.SyntaxError")
                    "syntax error"

                Expect.isTrue
                    (CypherTranslation.isMalformedStatementCode "Neo.ClientError.Statement.ParameterMissing")
                    "missing parameter"

                Expect.isTrue
                    (CypherTranslation.isMalformedStatementCode "Neo.ClientError.Statement.TypeError")
                    "type error"

                Expect.isFalse
                    (CypherTranslation.isMalformedStatementCode "Neo.ClientError.Security.Unauthorized")
                    "a security error is not a malformed query"

                Expect.isFalse
                    (CypherTranslation.isMalformedStatementCode "Neo.TransientError.Transaction.DeadlockDetected")
                    "a transient fault is not a malformed query"

                Expect.isFalse (CypherTranslation.isMalformedStatementCode "") "an absent code is not malformed"
        ]
    ]

// ── Live conformance arm — env-gated ─────────────────────────────────

let liveTests =
    match Environment.GetEnvironmentVariable "TOOLUP_TEST_NEO4J_URI" with
    | null
    | "" ->
        testList "Phase 68b — Neo4jGraphStore (live)" [
            ptestCase "skipped — TOOLUP_TEST_NEO4J_URI not set" <| fun _ -> ()
        ]
    | uri ->
        let user =
            Environment.GetEnvironmentVariable "TOOLUP_TEST_NEO4J_USER"
            |> Option.ofObj
            |> Option.defaultValue "neo4j"

        let password =
            Environment.GetEnvironmentVariable "TOOLUP_TEST_NEO4J_PASSWORD"
            |> Option.ofObj
            |> Option.defaultValue "neo4j"

        // A single shared driver (host-lifetime singleton). PropertyPartition
        // over the default database, so the arm runs on any Neo4j edition; each
        // factory call uses GUID-suffixed scopes so concurrent cases isolate.
        let driver = GraphDatabase.Driver(uri, AuthTokens.Basic(user, password))

        let config = Neo4jGraphStoreConfig.propertyPartition "neo4j"

        let store = Neo4jGraphStore.ofDriver config driver

        let factory () =
            let suffix = Guid.NewGuid().ToString("N").Substring(0, 8)
            store, "team-a-" + suffix, "team-b-" + suffix

        // Tier: `FullEngine` (Phase 752). Neo4j speaks full openCypher — it
        // runs `CREATE` and multi-hop patterns rather than refusing them,
        // and answers variable-length patterns with the path multiset. Until
        // 752 this binding was held to the in-memory floor's subset laws, so
        // it would have failed four cases the first time anyone ran it
        // (recorded at Phase 607 before a server existed to prove it).
        IGraphStoreContract.tests "Neo4jGraphStore" IGraphStoreContract.FullEngine factory