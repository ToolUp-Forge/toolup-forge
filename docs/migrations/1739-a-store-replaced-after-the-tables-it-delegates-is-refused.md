# Phase 1739 — a store replaced after the tables it delegates is refused

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Class:** behaviour change. No signature moves. A composition that replaced its fact store after declaring
`DelegateFacts` or `CoverageNarratives` in an earlier call is now refused; every other composition composes as before.

## What changes

`FactsComposeOptions.StoreImplementation` removes every earlier `IFactStore` registration. `DelegateFacts` and
`CoverageNarratives` decorate the store composed before them. Composed in a later call than those fields, a
replacement removed the decorated store and left the delegate writer bound to it, so the delegated tables were written
into a store no read looked at: every read of them answered nothing, and nothing said so. A coverage narrative composed
that way stopped committing, silently.

That composition is now refused when its registrations are applied, with `CompositionRefused` carrying
`InvalidDeclaration("FactsComposeOptions.StoreImplementation", reason)`. The reason names the fields, the delegated
tables and the order that works. The same holds for the obsolete builders (`withDelegateFacts` or
`withCoverageNarratives`, then `withFactStoreImplementation`) and for the PostgreSQL companion's
`PostgresFactStoreCompose.withPostgresFactStore`, which sets `StoreImplementation`.

**Before:** a root's `withOptions { … DelegateFacts = [ "sku-sales" ] }` followed by `withPostgresFactStore`, the
order that composer's documentation gave, started, and every read of `sku-sales` answered nothing.
**Now:** the same composition is refused at start, naming `DelegateFacts`, `'sku-sales'` and the order that works.

A second call that declares `DelegateFacts` (the record field, or the obsolete `withDelegateFacts` twice) is refused
too, with `InvalidDeclaration("FactsComposeOptions.DelegateFacts", reason)` naming both sets of tables. **Before:** such
a composition started and then hung at the first resolution of the fact store, because the second delegated store
resolved itself as its own inner store. **Now:** it is refused at start.

## Adopting it

Compose the replacement before the fields that decorate the store:

```fsharp skip=fragment
enabledApp
|> PostgresFactStoreCompose.withPostgresFactStore connectionString PostgresFactStoreOptions.defaults
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        DelegateFacts = [ "sku-sales" ]
}
```

or set `StoreImplementation` in the same record as `DelegateFacts`, where the composition orders them itself. A host
that delegates no table and composes no coverage narrative sees no difference, in either order. A composition that
declared the delegated tables both before and after its replacement is refused too: declare them once, after it.
A composition that declared `DelegateFacts` in two calls puts every table in one list in one call.
