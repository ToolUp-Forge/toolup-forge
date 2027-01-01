# ToolUp.KnowledgeBase

Document upload, extraction, multi-format parsing, ingestion-status surfacing, narrative-commit, and reset/dedup — the canonical user-facing consumer of `ToolUp.RAG`. Ships as a SDK companion (parallel to `ToolUp.AI` and `ToolUp.RAG`); apps that want a knowledge base import the props and reference the companion, apps that don't omit both.

## Why a companion (not a module under `src/Modules/`)

The KnowledgeBase module is sector-agnostic infrastructure: every analytical app on the SDK is a candidate consumer (a media-agency app, a legal-research app, a pharma-analytics app would all want the same upload + extract + index + dedup + narrative-commit surface). It is also the only entry under `src/Modules/` that hard-references `ToolUp.RAG.fsproj` — the companion split already exists in the build graph; promotion to `src/ToolUp.KnowledgeBase/` reflects it in the directory layout and aligns with the eventual NuGet split (Phase 11) and solution split (Phase 13).

## Why ToolUp.RAG and ToolUp.KnowledgeBase stay separate

RAG is general-purpose retrieval-augmentation infrastructure (vector store, retrieval pipeline, ingestion runtime, RAG-aware prompt builder); KB is the canonical user-facing consumer of that infrastructure. They are deliberately not merged because:

- RAG has documented non-KB consumers — module-emitted vectorisation via `VectorisationHandler`, AI conversation memory, third-party sync companions (Confluence, Notion, Slack), headless RAG deployments. Merging would force every such consumer to inherit KB's PDF / PPTX extraction surface and UI.
- Heavy NuGet deps (`PdfPig`, `DocumentFormat.OpenXml`) stay scoped to KB; deployments that want vector search without document upload don't pay the bundle cost.
- The split mirrors the AI / AIAssistant layering: ToolUp.AI is infrastructure, the AI-assistant module is the canonical consumer; ToolUp.RAG is infrastructure, KB is the canonical consumer. Promoting KB clarifies the boundary, it doesn't argue for fusion.

See [`src/ToolUp.RAG/README.md`](../ToolUp.RAG/README.md) for the full RAG surface.

## Layering

```
ToolUp.Platform       ← interfaces, shell, file management, scope, RBAC
   ↑
ToolUp.AI             ← agent loop, system-prompt composition, BYOK
   ↑
ToolUp.RAG            ← vector store, retrieval pipeline, ingestion runtime
   ↑
ToolUp.KnowledgeBase  ← document upload, extraction, KB UI, narrative-commit, reset
```

No cycles. RAG knows nothing about KB; KB depends on RAG (today). KB's server registers an `IIngestionStatusObserver` in the container and enqueues `IngestionJob`s; RAG calls every observer the container holds, knowing only the interface.

## Public surface

**Server** (`module KnowledgeBase.Server`):
- `knowledgeApi` — ToolUp.Remoting `KnowledgeApi` implementation (upload, list, delete, reset, ingest narrative, **add/update note**, **get/set AI context**).
- `makeIngestionStatusObserver` — factory for the knowledge base's `IIngestionStatusObserver`. `ToolUp.KnowledgeBase.Server.AICompose.register` registers it for you; call the factory only in a deployment that does not use `register`.
- `standingContextBuilder : IBlobStorage -> ILogger option -> SystemPromptBuilder` — opt-in AI prompt builder that reads the team's standing context per outer turn. Composed by the deployment in `composeWithAI`'s prompt list — KB never auto-injects it (AI doesn't depend on KB; the deployment's composition root is the only place that sees both).

**Client** (`module KnowledgeBase`):
- `KnowledgeBaseView.narrativeCommitHandler : NarrativeCommitHandler` — the "Save to Knowledge Base" broker. Set on `ClientConfig.Composition.Handlers.NarrativeCommitHandler` so other modules' Save buttons resolve (Phase 13a replaced the legacy `installNarrativeCommit ()` module-load side effect with this value).
- `KnowledgeBaseView.register ()` — returns the `ErasedModule` for SDK registration. Multi-page module with `/documents`, `/notes`, `/platform-library`, `/ai-context` pages.
- `KnowledgeBaseView.create : KnowledgeBaseConfig option -> ErasedModule` — the parameterised form behind `ConfiguredKnowledgeBase`; `create None` is `register ()`.
- `KnowledgeBaseMode` / `KnowledgeBaseConfig` (namespace `ToolUp.KnowledgeBase`) + `KnowledgeBaseClientConfig.withKnowledgeBase` (`ToolUp.KnowledgeBase.Client`) — the four-case override mode; see [below](#knowledgebasemode--swapping-the-kb-module-without-removing-imports).

**Shared** (`module SharedTypes`):
- `KnowledgeApi` record (ToolUp.Remoting contract) — adds `AddNote`, `UpdateNote`, `GetAIContext`, `SetAIContext`.
- `KnowledgeDocument`, `IngestionStatus`, `KnowledgeSource` (now `UploadedFile | FromNarrative _ | Note _`), `NoteSource`, `AddNoteRequest`, `UpdateNoteRequest`, `AIContextEntry`, `IngestionStatusUpdate`.
- `[<Literal>] IngestionStatusNotificationKey = "KnowledgeBase.IngestionStatus"` — published wire-format key. The AI-assistant side panel subscribes to this string literal directly so it does not need to depend on KB; the contract is published, not imported.

### Content kinds

The KB stores three content kinds, all in the same vector store and document index:

| Kind | Source | Ingestion path | Use |
|---|---|---|---|
| **Uploaded files** | `KnowledgeApi.UploadDocument` | extract → chunk → enqueue | PDFs, Office docs, CSV |
| **Narrative commits** | `KnowledgeApi.IngestNarrative` (via `Toolup.NarrativeCommit`) | re-chunk on commit | "Save to Knowledge Base" from a module's `NarrativeRenderer` |
| **Notes** | `KnowledgeApi.AddNote` / `UpdateNote` | paragraph-chunk → enqueue | Free-form team prose: decisions, conventions, context |

### Standing AI Context

A separate, single-blob piece of team-curated content the AI assistant sees on **every** message — the equivalent of a `CLAUDE.md` for the team. Stored at `knowledge/_ai-context.json` (one entry per scope) and exposed via `GetAIContext` / `SetAIContext`. Composed into the system prompt by `standingContextBuilder` per outer turn (per `SubmitMessage`). Owner/Admin-gated writes in Team / MultiTeam modes; rejected in Anonymous (no persistent scope).

## How to enable

`src/ToolUpApp-Server/ToolupApp-Server.fsproj`:

```xml
<Import Project="..\ToolUp.KnowledgeBase\ToolUp.KnowledgeBase.Server.props" />
<ProjectReference Include="..\ToolUp.KnowledgeBase\ToolUp.KnowledgeBase.fsproj" />
```

`src/ToolUpApp-Client/ToolupApp-Client.fsproj`:

```xml
<Import Project="..\ToolUp.KnowledgeBase\ToolUp.KnowledgeBase.Client.props" />
```

`src/ToolUpApp-Server/Server.fs` — register the API, the companion, and (opt-in) the standing-context builder:

```fsharp skip=fragment
let kbModule =
    ServerModule.create "KnowledgeBase"
    |> ServerModule.withGuardedApi (KnowledgeBase.Server.knowledgeApi (* deps *))

// `register` composes the AI tools, the narrative-commit door and the
// ingestion observer. RAG calls that observer as it indexes, so there is
// none to build or pass.
let app =
    ServerApp.empty
    |> ServerApp.withConfig config
    |> ServerApp.addModules [ kbModule ]
    |> ToolUp.KnowledgeBase.Server.AICompose.register
    |> RAGCompose.withRAG ragOptions

// Compose standing AI context into the AI system prompt. Order matters:
// platform → active-module → standing-context → page-narrative.
let aiAssistantConfig = {
    Branding = { ... }
    SystemPrompt = Some (Prompt.compose [
        Prompt.fromStatic platformPrefix
        Prompt.activeModuleContext
        KnowledgeBase.Server.standingContextBuilder blobStorage (Some logger)
        Prompt.currentNarrativeContext
    ])
}
```

`src/ToolUpApp-Client/Client.fs` — register the module + narrative handler:

```fsharp skip=fragment
let config, modules =
    KnowledgeBaseClientConfig.withKnowledgeBase DefaultKnowledgeBase config modules

Client.run config modules
```

(The pre-Phase-1e shape — `Client.run config [ ...; KnowledgeBaseView.register (); ... ]` with `Handlers.NarrativeCommitHandler = Some KnowledgeBaseView.narrativeCommitHandler` set by hand — still works and is unchanged.)

**The platform library is mounted by the deployment, not by the companion.** The Platform Library page
and the `_sdk.PlatformKnowledgeAdmin` module read `IPlatformKnowledgeApi`, which a deployment serves by
recording it on a module: `|> ServerModule.withGuardedApi KnowledgeBase.Server.platformKnowledgeApi`.
Since Phase 1442 the client asks only where the deployment serves it: a deployment composed through
`ServerApp` names the module and tier APIs it serves to the signed-in user
(`AccessibleModulesResponse.ServedApis`), and a module reads `ClientModuleContext.serves` before it
reads or listens. The Knowledge Base's own tiers (RAG, AI, the usage endpoint) describe their routes, so
composing them leaves the answer definite. Where the library is not served, neither module requests it
and both say "No Platform Library is available here." Where the answer is not known (a module composes a
raw `withHandlers` route, or the deployment appends a raw handler of its own, which could serve
anything), the modules ask as before and read a 404 as "none here", never as an error.

To remove the knowledge base from a deployment: strip the two props imports + the project reference + the registrations above. The build is clean without them. Removing `standingContextBuilder` from the prompt-builder list leaves AI behaviour unchanged — the builder is opt-in. To keep the imports but swap the module, use `ExternalKnowledgeBase` instead.

## `KnowledgeBaseMode` — swapping the KB module without removing imports

`KnowledgeBaseMode` (Phase 1e) is a four-case override mode in the same shape as the shell's `SlotFill`. It lets a deployment substitute a custom KB module — a Confluence sync, a Notion sync, custom dedup rules, a custom permission model — while leaving the props imports and the project reference in place.

```fsharp skip=fragment
open ToolUp.KnowledgeBase          // KnowledgeBaseMode, KnowledgeBaseConfig
open ToolUp.KnowledgeBase.Client   // KnowledgeBaseClientConfig

let clientConfig, modules =
    KnowledgeBaseClientConfig.withKnowledgeBase DefaultKnowledgeBase clientConfig modules

Client.run clientConfig modules      // or: AIClientConfig.run aiSlots clientConfig modules
```

| Case | Sidebar module | `Handlers.NarrativeCommitHandler` |
|---|---|---|
| `NoKnowledgeBase` | none | untouched |
| `DefaultKnowledgeBase` | built-in KB + `_sdk.PlatformKnowledgeAdmin` | the companion's, when the consumer supplied none |
| `ConfiguredKnowledgeBase cfg` | built-in KB, re-branded (`Name` / `Icon` / `Group`) + the content admin | as above |
| `ExternalKnowledgeBase m` | `m`, and nothing else | untouched — the external KB wires its own |

The DU lives in the companion's client tier, not on `ClientConfig`: `ToolUp.Platform.Client` takes no dependency on a companion, and `DefaultKnowledgeBase` has to construct the companion's own module — the same reason `AISlotFills` lives in `ToolUp.AI.Client`. The transform is therefore a companion-owned `ClientConfig * ErasedModule list` function that composes under either entry point.

The mode governs *client* auto-injection only. On the server, the composition root registers the `KnowledgeApi`, calls `ToolUp.KnowledgeBase.Server.AICompose.register` and, if it wants it, adds `standingContextBuilder`. `register` brings the ingestion observer with it: over the blob storage the deployment runs with (the encrypted one where encryption is composed), its knowledge catalog and its notification channel.

A deployment that never calls `withKnowledgeBase` is unchanged (GP 11): there is no SDK-side default mode, and the direct `KnowledgeBaseView.register ()` registration keeps working. The three integration contracts an `ExternalKnowledgeBase` must honour are documented on the DU case itself and in [`docs/knowledge-base/extending.md`](../../docs/knowledge-base/extending.md).

## Companion docs

- `TECHNICAL_GUIDE.md` — three integration contracts (NarrativeCommit handler, `IIngestionStatusObserver`, notification-key contract), reset/dedup semantics, file-extraction notes.
