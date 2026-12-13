# A declared stored page is seeded at start

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server, the next release. The class is additive: a compose step, two records, an
exception and a start hook. Nothing existing changes shape.

**Affected:** a deployment that composes the page store (`PageDocumentStoreCompose.withPageDocumentStore`) and
ships pages whose compiled defaults should be in the store before the first request. A deployment that does not
compose the new step starts exactly as before.

**First adopter:** a downstream consumer, fuaran#2923, which offers each generated page's seed through this step
rather than seeding on the request path. <!-- OSS-BOUNDARY-EXEMPT: a bare roadmap citation (side#number); the boundary admits the ordinal. -->

## Adopting it

```fsharp skip=fragment
ServerApp.empty
|> PageDocumentStoreCompose.withPageDocumentStore PageStoreOptions.defaults
|> PageDocumentStoreCompose.withPageSeeds [
    { Module = "trade"; Page = "daily" }, (fun () -> Pages.dailySeed ())
]
```

Each entry pairs a page with the function returning its `PageSeed`: the page's canonical wire JSON and its
demanded-document sidecar. When the host starts, the step offers each seed once, in declaration order, through
`IPageDocumentStore.Seed`, and the start waits for it. Every process profile runs it, so each replica offers the
same seeds; a replica that loses the race to write a page offers it again and reads what the winner stored.

## Who writes the seed

Nothing in the composition supplies a scope or a principal. The step writes as the system actor
`system:page-seed-at-start` under the platform shard, and forge mints both: the scope through an internal mint
that can name no scope but the platform's, the actor as an instance the store recognises by reference. A context a
consumer builds with `AccessContext.system "page-seed-at-start"` is equal in value and is still an ordinary caller
holding no role.

Offering a page's compiled default is the deployment's own act, like deploying its code, and the platform layer is
the operator's. So the actor holds exactly what `Seed` needs and nothing wider. `Seed` writes only a page that has
no seed, and the store refuses the actor `Reseed`, `Detach`, `AppendOps` and `ResetLayer` (each refusal audited as
`PageWriteRefused`), even where a permission document grants `SavePlatform` to its id. The audit row of a seed
written at start (`PageReseeded`, with no previous seed hash) names the actor as `ActorId`.

## What a start does with each page

| Outcome | Logged | The start |
|---|---|---|
| `Seeded` | info, with the seed hash and version | goes on |
| `AlreadySeeded` | info. Nothing is written and no audit row is recorded | goes on |
| `Diverged` | a warning naming the page, the stored seed's hash and the offered seed's hash | goes on; the stored seed stands |
| `Detached` | a warning naming the page and both hashes | goes on; the stored document stands |
| a store refusal | | fails with `PageSeedRefused(page, error)`, naming the page |

A diverged page is not adopted: adopting a new compiled default is an operator's `Reseed`, recorded as their act.
Each outcome is also recorded on the `PageSeedReport` singleton the step registers. Its `Results` list one
`PageSeedResult` per page (`Page`, `OfferedSeedHash`, `Outcome`) in declaration order, so an operator reads a
diverged or detached page from the running deployment rather than from the start's log.

## Refused at composition

The step raises `CompositionRefused`:

- `MissingDependency` when it is composed before `withPageDocumentStore`;
- `InvalidDeclaration` when a page is declared twice, or when the step is composed twice. Declare every page in one
  call.

## Also new

`Hosting.atStartAsync` is `Hosting.atStart` for work the start must wait for: `StartAsync` awaits the given
`Async`, and an exception it raises fails the start.
