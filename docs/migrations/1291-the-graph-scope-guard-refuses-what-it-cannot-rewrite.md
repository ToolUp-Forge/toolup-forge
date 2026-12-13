# forge#1291: the graph scope guard refuses what it cannot rewrite

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Graph.Core (`CypherScopeGuard.rewrite`, new), ToolUp.Graph.Neo4j
(`CypherTranslation.injectScopeGuard`, `CypherScopeGuardException`) and ToolUp.Graph.AGE
(`CypherToAgeSql.injectScopeGuard`, `AgeScopeGuardException`).

**Affected:** a deployment that runs the Neo4j or AGE graph store under property-partition isolation
(`Neo4jGraphStoreConfig.propertyPartition`, `AgeGraphStoreConfig.propertyPartition`) and passes its own Cypher to
`IGraphStore.Query`. Multi-database and graph-per-tenant isolation run query text verbatim, as before; the structured
operations (`UpsertNode`, `GetNode`, `Neighbours`, …) are unchanged.

**Breaking in behaviour:** under property-partition isolation, `Query` text is now scoped by a scanner that reads
strings, quoted identifiers, comments and parameters exactly and finds every node pattern by its position, and a query
it cannot prove scoped answers `Error(MalformedQuery reason)` and never reaches the database. Before, a node pattern the
old pattern match did not recognise ran unscoped and could read or write another scope's nodes.

## What a query now gets refused for

| The query… | Refusal reason names | The edit |
|---|---|---|
| names the reserved `_scope` key anywhere (a property map, `n._scope`, a string literal) | the reserved scope key | drop it; the store scopes every node pattern itself |
| calls a procedure (`CALL db.labels()`, `CALL apoc.…`) | the procedure | run it outside the partitioned store, or use multi-database / graph-per-tenant isolation |
| writes a computed key (`SET n[$k] = …`) or assigns a whole map that is not a literal (`SET n = m`, `SET n += properties(m)`) | the write | name the properties: `SET n.x = m.x`, or `SET n += {x: m.x}` |
| holds a node pattern the scanner cannot read: a label expression (alternatives, negation, `IS A`), a parameter property map (`(n $props)`), a quantified path group | the pattern | write the labels as `:A:B` and the properties as a literal map of parameters: `(n {name: $name})` |
| holds a character the scanner does not read (a Unicode dash or arrow head, a backslash outside a string) | the character and its offset | write the ASCII form: `-`, `<`, `>` |

What now works that did not: a function call inside a node pattern's property map
(`MATCH (n:Doc {d: date($x)})`) is scoped and runs, where it ran across every scope before; a pattern written against
its keyword (`MATCH(n)`) is scoped, where it ran unscoped.

## Surface

```diff
+ ToolUp.Graph.CypherScopeGuard.rewrite : scopeKey: string -> scopeParam: string -> cypher: string -> Result<string, string>
+ CypherScopeGuardException(cypher: string, reason: string)    // the one-argument constructor stays
+ CypherScopeGuardException.Reason : string
+ AgeScopeGuardException(cypher: string, reason: string)       // the one-argument constructor stays
+ AgeScopeGuardException.Reason : string
```

A caller that catches either exception keeps working; its message now leads with the reason.
