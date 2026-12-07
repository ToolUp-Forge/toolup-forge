// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Graph

// ─── IGraphStore — the graph-data substrate interface ───────────────
//
// A portable, openCypher-keyed graph store. The in-memory default
// (`ToolUp.Graph.InMemory`) is the GP-2 zero-dependency floor; the engine
// tiers (Kùzu / Neo4j / AGE) are opt-in companions that answer the *same
// query text*, so a consumer develops against in-memory and deploys
// against an engine with zero domain-code change.
//
// **Scope isolation is structural (GP 4).** Every method takes `scopeId`
// as its first parameter — the same discipline `IEntityStore` /
// `IDataObjectStore` / `IBlobStorage` carry. An implementation derives
// its storage partition from `scopeId`, so a cross-tenant read is
// unrepresentable: there is no method that reaches nodes outside the
// supplied scope, and `Query` parameters cannot name another tenant's
// subgraph. The conformance pack (`IGraphStoreContract`) asserts a
// query in scope A cannot observe scope B's nodes — a tested invariant,
// not a "remember to filter" convention.
//
// Six-rule portability audit (GP 12):
//   1. Identity by value      — `NodeId` / `EdgeId` / `scopeId: string`.
//                               No live handles cross the boundary.
//   2. Async at every boundary — every method returns `Async<_>`.
//   3. Retry/supervision as data — mutating + query paths surface
//                               transient faults as `GraphError.TransientFailure`
//                               (a retryable value the caller loops on).
//                               There is no `OnFailure: exn -> unit`
//                               callback — supervision semantics never
//                               leak through the signature. Pure reads
//                               (`GetNode` / `Neighbours`) model their only
//                               failure — absence — as `option` / empty
//                               list.
//   4. Stateless between calls — no method assumes in-memory state
//                               survives between invocations. A grain that
//                               deactivates, or an actor that restarts,
//                               re-derives every result from `scopeId` +
//                               its backing store.
//   5. No cross-shard ordering — `Query` promises row order only when the
//                               query carries `ORDER BY`. Absent a sort,
//                               `Rows` order is unspecified (the
//                               conformance pack asserts the *contract*,
//                               not a specific order).
//   6. Precision at lower bound — `PropertyValue` tops out at `int64` /
//                               `float` (see `Types.fs`); no `decimal`
//                               promise an engine can't honour.

/// The portable graph-data store. Traversal-shaped queries the relational
/// `IEntityStore` cannot express in one round-trip: variable-length
/// paths, neighbourhood expansion, reachability.
///
/// **Stateless contract.** Every operation derives its result from
/// `scopeId` + the backing store; nothing is assumed to survive between
/// calls (rule 4).
type IGraphStore =
    /// Insert or replace a node by its `Id` within `scopeId`. Returns the
    /// node's id. Transient backend faults surface as
    /// `GraphError.TransientFailure`.
    abstract UpsertNode: scopeId: string * node: GraphNode -> Async<Result<NodeId, GraphError>>

    /// Insert or replace an edge by its `Id` within `scopeId`. Both
    /// endpoints must already exist in the scope; a missing endpoint
    /// returns `GraphError.DanglingEdge`.
    abstract UpsertEdge: scopeId: string * edge: GraphEdge -> Async<Result<EdgeId, GraphError>>

    /// Delete a node and every edge incident on it within `scopeId`.
    /// Idempotent: deleting an absent node returns `Ok`.
    abstract DeleteNode: scopeId: string * id: NodeId -> Async<Result<unit, GraphError>>

    /// Delete an edge within `scopeId`. Idempotent: deleting an absent
    /// edge returns `Ok`.
    abstract DeleteEdge: scopeId: string * id: EdgeId -> Async<Result<unit, GraphError>>

    /// Fetch a node by id. `None` when the `(scopeId, id)` pair has no
    /// node — absence is modelled as `option`, not an error.
    abstract GetNode: scopeId: string * id: NodeId -> Async<GraphNode option>

    /// The immediate neighbours of a node, following edges in `direction`
    /// and (optionally) filtered to `edgeLabel`. `None` label matches any
    /// relationship type. Returns the neighbour *nodes*, deduplicated.
    /// An absent source node yields an empty list.
    abstract Neighbours:
        scopeId: string * id: NodeId * direction: Direction * edgeLabel: EdgeLabel option -> Async<GraphNode list>

    /// Run a parameterised openCypher query against `scopeId`.
    ///
    /// Malformed queries and transient faults surface as `GraphError`.
    /// A construct *outside the implementation's documented subset* throws
    /// `CypherSubsetException` (naming the offending clause) rather than
    /// returning a wrong result — the acceptance-critical "never silently
    /// wrong" property. The in-memory default's subset is the documented
    /// portability floor: a query that runs against it is guaranteed to
    /// run against every engine companion (the reverse is not promised).
    ///
    /// An engine companion that keeps several scopes in one database runs
    /// the text only after `CypherScopeGuard` has scoped every node pattern
    /// in it, and answers `MalformedQuery` for a query the guard cannot
    /// prove scoped (the reserved scope key named in the text, a procedure
    /// call, a node pattern it cannot read). None runs unscoped.
    abstract Query: scopeId: string * query: CypherQuery -> Async<Result<GraphResultSet, GraphError>>

// ─── The property-partition scope guard ─────────────────────────────
//
// An engine companion that keeps several scopes in ONE database stamps a
// reserved scope property on every node and edge, and can only run a
// consumer's `Query` text after rewriting it so every node pattern carries
// that property. This module is the rewrite, shared so each engine binding
// enforces the identical rule.
//
// It is a lexical scanner over openCypher, not a grammar: strings, quoted
// identifiers, comments and parameters are read exactly, brackets are paired,
// and a parenthesised group is a NODE PATTERN by its position — at the depth of
// a MATCH / MERGE / CREATE clause, against a relationship arrow, first inside
// a subquery brace, or opening a pattern comprehension. Its contents are then
// read as `(variable :Label… {map} WHERE …)`. What it cannot read it refuses:
//
//   • a node pattern outside that shape (a label expression, a parameter
//     property map, a quantified group) — it cannot be scoped;
//   • the reserved scope key named anywhere in the text — it could override
//     or forge the injected scope;
//   • a procedure call — its results arrive without a node pattern;
//   • a SET / REMOVE item that writes a computed key or a whole map that is
//     not a literal — it could write the reserved key;
//   • a character, escape or unterminated run the scanner does not read —
//     the engine might read it differently.
//
// After rewriting, the result is scanned again and refused unless every node
// pattern opens its property map with the scope clause and the scope key
// appears nowhere else.

/// The property-partition scope guard for openCypher query text, shared by the
/// engine companions that keep several scopes in one database. `rewrite`
/// returns the query with the scope clause injected into every node pattern,
/// or the reason it refuses the query. It never returns a query it could not
/// prove scoped.
[<RequireQualifiedAccess>]
module CypherScopeGuard =

    open System
    open System.Text

    type private TokenKind =
        | Word
        | QuotedWord
        | StringLiteral
        | Parameter
        | Number
        | Symbol

    type private Token = {
        Kind: TokenKind
        Start: int
        End: int
        /// The decoded text: a word or number as written, a quoted run without
        /// its quotes and with its escapes applied, a parameter's name.
        Value: string
    }

    type private GuardRefusal(reason: string) =
        inherit Exception(reason)

    let private refuse (reason: string) : 'a = raise (GuardRefusal reason)

    let private isWordStart (c: char) = Char.IsLetter c || c = '_'

    let private isWordPart (c: char) = Char.IsLetterOrDigit c || c = '_'

    let private hexDigit (c: char) : int64 =
        if c >= '0' && c <= '9' then int64 c - int64 '0'
        elif c >= 'a' && c <= 'f' then int64 c - int64 'a' + 10L
        elif c >= 'A' && c <= 'F' then int64 c - int64 'A' + 10L
        else refuse "the query holds a malformed unicode escape"

    /// Scan a quoted run from its opening quote: the index past its closing
    /// quote, and its decoded text. A string literal takes backslash escapes. A
    /// backtick identifier doubles its backticks and may hold no backslash:
    /// engines disagree on whether one escapes, and a run the engine ends
    /// elsewhere is a query the guard has misread.
    let private scanQuoted (text: string) (start: int) : int * string =
        let quote = text.[start]
        let decoded = StringBuilder()
        let mutable i = start + 1
        let mutable closed = false

        while not closed do
            if i >= text.Length then
                refuse "the query holds an unterminated string literal or quoted identifier"

            let c = text.[i]

            if c = quote then
                if quote = '`' && i + 1 < text.Length && text.[i + 1] = '`' then
                    decoded.Append '`' |> ignore
                    i <- i + 2
                else
                    closed <- true
                    i <- i + 1
            elif c = '\\' then
                if quote = '`' || i + 1 >= text.Length then
                    refuse "the query holds a backslash the guard does not read"

                let escape = text.[i + 1]

                let width =
                    match escape with
                    | 'u' -> 4
                    | 'U' -> 8
                    | _ -> 0

                if width > 0 then
                    if i + 2 + width > text.Length then
                        refuse "the query holds a malformed unicode escape"

                    let mutable code = 0L

                    for k in i + 2 .. i + 1 + width do
                        code <- code * 16L + hexDigit text.[k]

                    decoded.Append(if code < 0x10000L then char code else '�') |> ignore
                    i <- i + 2 + width
                else
                    let unescaped =
                        match escape with
                        | 'n' -> '\n'
                        | 't' -> '\t'
                        | 'r' -> '\r'
                        | 'b' -> '\b'
                        | 'f' -> '\f'
                        | other -> other

                    decoded.Append unescaped |> ignore
                    i <- i + 2
            else
                decoded.Append c |> ignore
                i <- i + 1

        i, decoded.ToString()

    let private tokenize (text: string) : Token[] =
        let tokens = ResizeArray<Token>()
        let n = text.Length
        let mutable i = 0

        let add kind start finish value =
            tokens.Add {
                Kind = kind
                Start = start
                End = finish
                Value = value
            }

        let wordEnd (from: int) =
            let mutable k = from

            while k < n && isWordPart text.[k] do
                k <- k + 1

            k

        while i < n do
            let c = text.[i]
            let next = if i + 1 < n then text.[i + 1] else ' '

            if Char.IsWhiteSpace c then
                i <- i + 1
            elif c = '/' && next = '/' then
                while i < n && text.[i] <> '\n' && text.[i] <> '\r' do
                    i <- i + 1
            elif c = '/' && next = '*' then
                let close = text.IndexOf("*/", i + 2, StringComparison.Ordinal)

                if close < 0 then
                    refuse "the query holds an unterminated comment"

                i <- close + 2
            elif c = '\'' || c = '"' then
                let finish, value = scanQuoted text i
                add StringLiteral i finish value
                i <- finish
            elif c = '`' then
                let finish, value = scanQuoted text i
                add QuotedWord i finish value
                i <- finish
            elif c = '$' then
                if next = '`' then
                    let finish, value = scanQuoted text (i + 1)
                    add Parameter i finish value
                    i <- finish
                elif isWordPart next then
                    let finish = wordEnd (i + 1)
                    add Parameter i finish (text.Substring(i + 1, finish - i - 1))
                    i <- finish
                else
                    refuse "the query holds a '$' that names no parameter"
            elif isWordStart c then
                let finish = wordEnd i
                add Word i finish (text.Substring(i, finish - i))
                i <- finish
            elif Char.IsDigit c then
                let mutable k = i + 1

                while k < n && (isWordPart text.[k] || text.[k] = '.') do
                    k <- k + 1

                add Number i k (text.Substring(i, k - i))
                i <- k
            elif c < '\u0080' && c <> '\\' && (Char.IsPunctuation c || Char.IsSymbol c) then
                add Symbol i (i + 1) (string c)
                i <- i + 1
            else
                refuse (sprintf "the query holds a character the guard does not read (U+%04X at offset %d)" (int c) i)

        tokens.ToArray()

    let private isSymbol (tokens: Token[]) (i: int) (symbol: string) =
        i >= 0
        && i < tokens.Length
        && tokens.[i].Kind = Symbol
        && tokens.[i].Value = symbol

    let private isWordLike (tokens: Token[]) (i: int) =
        i >= 0
        && i < tokens.Length
        && (tokens.[i].Kind = Word || tokens.[i].Kind = QuotedWord)

    /// Token `i` read as a keyword (upper-cased): a bare word that is not a
    /// property name (after `.`), a label (after `:`) or a map key (before `:`).
    let private keywordAt (tokens: Token[]) (i: int) : string option =
        if i < 0 || i >= tokens.Length || tokens.[i].Kind <> Word then
            None
        elif
            isSymbol tokens (i - 1) "."
            || isSymbol tokens (i - 1) ":"
            || isSymbol tokens (i + 1) ":"
        then
            None
        else
            Some(tokens.[i].Value.ToUpperInvariant())

    /// The clauses whose own bracket depth holds node patterns.
    let private patternClauses = set [ "MATCH"; "MERGE"; "CREATE" ]

    /// The keywords that open a clause, and so end the one before.
    let private clauseKeywords =
        set [
            "MATCH"
            "MERGE"
            "CREATE"
            "WHERE"
            "WITH"
            "RETURN"
            "UNWIND"
            "SET"
            "REMOVE"
            "DELETE"
            "DETACH"
            "CALL"
            "YIELD"
            "UNION"
            "ORDER"
            "SKIP"
            "LIMIT"
            "FOREACH"
            "LOAD"
            "USE"
            "USING"
            "FINISH"
            "OPTIONAL"
            "ON"
        ]

    /// The scanned query: its tokens, each bracket's partner, whether each `(`
    /// opens a node pattern, and the clause in force at each token's depth.
    type private Scan = {
        Text: string
        Tokens: Token[]
        Partner: int[]
        IsNodePattern: bool[]
        Clause: string[]
    }

    let private pairBrackets (tokens: Token[]) : int[] =
        let partner = Array.create tokens.Length -1
        let open' = ResizeArray<int>()

        for i in 0 .. tokens.Length - 1 do
            if tokens.[i].Kind = Symbol then
                match tokens.[i].Value with
                | "("
                | "["
                | "{" -> open'.Add i
                | ")"
                | "]"
                | "}" as closing ->
                    if open'.Count = 0 then
                        refuse "the query's brackets do not balance"

                    let o = open'.[open'.Count - 1]
                    open'.RemoveAt(open'.Count - 1)

                    let expected =
                        match closing with
                        | ")" -> "("
                        | "]" -> "["
                        | _ -> "{"

                    if tokens.[o].Value <> expected then
                        refuse "the query's brackets do not balance"

                    partner.[o] <- i
                    partner.[i] <- o
                | _ -> ()

        if open'.Count > 0 then
            refuse "the query's brackets do not balance"

        partner

    let private scan (text: string) : Scan =
        let tokens = tokenize text
        let partner = pairBrackets tokens
        let isNodePattern = Array.create tokens.Length false
        let clauseAt = Array.create tokens.Length ""
        // The clause in force at each open bracket depth (index 0 = top level).
        let clause = ResizeArray<string>([ "" ])

        // `i` follows a relationship's arrow: `]-` `--` `<-` or `->`, past an
        // optional quantifier (`+`, `*`, `{m,n}`).
        let afterRelationship (i: int) =
            let mutable j = i - 1

            if isSymbol tokens j "+" || isSymbol tokens j "*" then
                j <- j - 1
            elif isSymbol tokens j "}" then
                j <- partner.[j] - 1

            (isSymbol tokens j ">" && isSymbol tokens (j - 1) "-")
            || (isSymbol tokens j "-"
                && (isSymbol tokens (j - 1) "]"
                    || isSymbol tokens (j - 1) "-"
                    || isSymbol tokens (j - 1) "<"))

        // `close` precedes a relationship: `-[` `--` `->` or `<-`.
        let beforeRelationship (close: int) =
            (isSymbol tokens (close + 1) "-"
             && (isSymbol tokens (close + 2) "["
                 || isSymbol tokens (close + 2) "-"
                 || isSymbol tokens (close + 2) ">"))
            || (isSymbol tokens (close + 1) "<" && isSymbol tokens (close + 2) "-")

        for i in 0 .. tokens.Length - 1 do
            match keywordAt tokens i with
            | Some keyword when clauseKeywords.Contains keyword ->
                // `ON MATCH SET` / `ON CREATE SET` belong to a MERGE; they open
                // no pattern clause.
                let underOn =
                    (keyword = "MATCH" || keyword = "CREATE")
                    && keywordAt tokens (i - 1) = Some "ON"

                if not underOn then
                    clause.[clause.Count - 1] <- keyword
            | _ -> ()

            clauseAt.[i] <- clause.[clause.Count - 1]

            if tokens.[i].Kind = Symbol then
                match tokens.[i].Value with
                | "(" ->
                    let previous =
                        if i > 0 && tokens.[i - 1].Kind = Word then
                            Some(tokens.[i - 1].Value.ToUpperInvariant())
                        else
                            None

                    let close = partner.[i]

                    isNodePattern.[i] <-
                        previous <> Some "SHORTESTPATH"
                        && previous <> Some "ALLSHORTESTPATHS"
                        && keywordAt tokens (i - 1) <> Some "CALL"
                        && (patternClauses.Contains clause.[clause.Count - 1]
                            || isSymbol tokens (i - 1) "{"
                            || afterRelationship i
                            || beforeRelationship close
                            || (isSymbol tokens (i - 1) "["
                                && (isSymbol tokens (close + 1) "|" || keywordAt tokens (close + 1) = Some "WHERE")))

                    clause.Add ""
                | "["
                | "{" -> clause.Add ""
                | ")"
                | "]"
                | "}" -> clause.RemoveAt(clause.Count - 1)
                | _ -> ()

        {
            Text = text
            Tokens = tokens
            Partner = partner
            IsNodePattern = isNodePattern
            Clause = clauseAt
        }

    /// Refuse what no rewrite can scope: a procedure call, and a SET / REMOVE
    /// item that writes a computed key or a whole map that is not a literal.
    let private refuseUnscopable (s: Scan) =
        let tokens = s.Tokens

        for i in 0 .. tokens.Length - 1 do
            if keywordAt tokens i = Some "CALL" && isWordLike tokens (i + 1) then
                let mutable k = i + 1
                let name = StringBuilder(tokens.[k].Value)

                while isSymbol tokens (k + 1) "." && isWordLike tokens (k + 2) do
                    name.Append('.').Append(tokens.[k + 2].Value) |> ignore
                    k <- k + 2

                refuse (
                    sprintf "the query calls the procedure %s, whose results the guard cannot scope" (name.ToString())
                )

            let itemStart =
                match keywordAt tokens (i - 1) with
                | Some "SET"
                | Some "REMOVE" -> true
                | _ -> isSymbol tokens (i - 1) ","

            if
                (s.Clause.[i] = "SET" || s.Clause.[i] = "REMOVE")
                && itemStart
                && isWordLike tokens i
            then
                let target = tokens.[i].Value

                if isSymbol tokens (i + 1) "[" then
                    refuse (
                        sprintf
                            "the query writes a computed property key on %s, which could set the reserved scope key"
                            target
                    )

                let assignedAt =
                    if isSymbol tokens (i + 1) "=" then
                        Some(i + 2)
                    elif isSymbol tokens (i + 1) "+" && isSymbol tokens (i + 2) "=" then
                        Some(i + 3)
                    else
                        None

                match assignedAt with
                | Some j when not (isSymbol tokens j "{") ->
                    refuse (
                        sprintf
                            "the query assigns %s a whole property map that is not a literal, which could set the reserved scope key"
                            target
                    )
                | _ -> ()

    /// A node pattern read as `(variable :Label… {map} WHERE …)`.
    type private NodePattern = {
        /// The `{` of its property map, when it has one.
        Map: int option
        /// The last variable or label token, where a new map is inserted.
        Anchor: int option
        WhereFollows: bool
    }

    let private readNodePattern (s: Scan) (o: int) : NodePattern =
        let tokens = s.Tokens
        let close = s.Partner.[o]

        let shown () =
            s.Text.Substring(tokens.[o].Start, tokens.[close].End - tokens.[o].Start)

        let mutable k = o + 1
        let mutable anchor = None

        if k < close && isWordLike tokens k && keywordAt tokens k <> Some "WHERE" then
            anchor <- Some k
            k <- k + 1

        while k < close && isSymbol tokens k ":" do
            if k + 1 < close && isWordLike tokens (k + 1) then
                anchor <- Some(k + 1)
                k <- k + 2
            else
                refuse (sprintf "the guard cannot read the labels of the node pattern %s" (shown ()))

        let mutable map = None

        if k < close && isSymbol tokens k "{" then
            map <- Some k
            k <- s.Partner.[k] + 1
        elif k < close && tokens.[k].Kind = Parameter then
            refuse (
                sprintf
                    "the node pattern %s takes its properties from a parameter, which cannot carry the scope"
                    (shown ())
            )

        let whereFollows = k < close && keywordAt tokens k = Some "WHERE"

        if not whereFollows && k <> close then
            refuse (sprintf "the guard cannot read the node pattern %s" (shown ()))

        {
            Map = map
            Anchor = anchor
            WhereFollows = whereFollows
        }

    let private namesKey (scopeKey: string) (t: Token) =
        (t.Kind = Word || t.Kind = QuotedWord || t.Kind = StringLiteral)
        && t.Value = scopeKey

    /// Refuse a rewritten query unless every node pattern opens its property
    /// map with the scope clause, and the scope key appears nowhere else.
    let private verify (scopeKey: string) (scopeParam: string) (rewritten: string) =
        let s = scan rewritten
        refuseUnscopable s
        let tokens = s.Tokens
        let mutable injected = Set.empty

        for o in 0 .. tokens.Length - 1 do
            if s.IsNodePattern.[o] then
                let opensWithScope =
                    match (readNodePattern s o).Map with
                    | Some m when
                        m + 3 < tokens.Length
                        && tokens.[m + 1].Kind = Word
                        && tokens.[m + 1].Value = scopeKey
                        && isSymbol tokens (m + 2) ":"
                        && tokens.[m + 3].Kind = Parameter
                        && tokens.[m + 3].Value = scopeParam
                        ->
                        injected <- injected.Add(m + 1)
                        true
                    | _ -> false

                if not opensWithScope then
                    refuse (
                        sprintf
                            "after rewriting, the node pattern %s still lacks the scope clause"
                            (rewritten.Substring(tokens.[o].Start, tokens.[s.Partner.[o]].End - tokens.[o].Start))
                    )

        tokens
        |> Array.iteri (fun i t ->
            if namesKey scopeKey t && not (injected.Contains i) then
                refuse (sprintf "the query names the reserved scope key %s" scopeKey))

    /// Rewrite `cypher` so every node pattern carries `scopeKey: $scopeParam`,
    /// merged as the first entry of its property map (a map is added where the
    /// pattern has none). `Error` names why the query was refused instead: a
    /// node pattern the guard cannot read, the scope key named in the text, a
    /// procedure call, or a write that could set the scope key. A query that
    /// holds no node pattern is returned unchanged.
    let rewrite (scopeKey: string) (scopeParam: string) (cypher: string) : Result<string, string> =
        try
            let s = scan cypher
            refuseUnscopable s

            if s.Tokens |> Array.exists (namesKey scopeKey) then
                refuse (sprintf "the query names the reserved scope key %s" scopeKey)

            let scopeClause = sprintf "%s: $%s" scopeKey scopeParam

            let insertions = [
                for o in 0 .. s.Tokens.Length - 1 do
                    if s.IsNodePattern.[o] then
                        let pattern = readNodePattern s o

                        match pattern.Map, pattern.Anchor with
                        | Some m, _ ->
                            let empty = isSymbol s.Tokens (m + 1) "}"
                            s.Tokens.[m].End, (if empty then scopeClause else scopeClause + ", ")
                        | None, Some a -> s.Tokens.[a].End, sprintf " {%s}" scopeClause
                        | None, None ->
                            s.Tokens.[o].End, sprintf "{%s}%s" scopeClause (if pattern.WhereFollows then " " else "")
            ]

            let rewritten =
                insertions
                |> List.sortByDescending fst
                |> List.fold (fun (text: string) (at, clause) -> text.Insert(at, clause)) cypher

            verify scopeKey scopeParam rewritten
            Ok rewritten
        with :? GuardRefusal as refusal ->
            Error refusal.Message

    /// The names of the parameters `cypher` references (`$name`, `` $`name` ``),
    /// read by the same scanner as `rewrite`, so a `$` inside a string literal or
    /// a comment names none. `Error` names why the scanner could not read the text.
    let parameters (cypher: string) : Result<Set<string>, string> =
        try
            tokenize cypher
            |> Array.choose (fun t -> if t.Kind = Parameter then Some t.Value else None)
            |> Set.ofArray
            |> Ok
        with :? GuardRefusal as refusal ->
            Error refusal.Message