# Phase 1284: a write gate states its verdict for every subject kind

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Who this is for:** a deployment whose machine callers (service-account tokens) or share-link holders write
through the platform's configuration-style APIs, and a consumer that hand-writes an Owner/Admin write gate of its
own. **Behaviour change, additive surface:** the platform's write gates no longer admit a claim bearer by default.

## What changes

1. **One function decides.** `ToolUp.Platform.Config.WriteGate.require` (in `ToolUp.Platform.Server.Config`)
   is the write gate of the configuration, user-schema, feature-flag, maintenance, data-migration,
   module-visibility, job, data-source and model-execution APIs, of form authoring (`IFormApi` schema writes and
   the Owner/Admin view of submissions) and of the AI settings API. It names every subject kind:

   | Subject | Verdict |
   |---|---|
   | `TeamMember` | writes when its role on the team is `Owner` or `Admin` (unchanged) |
   | `AuthenticatedUser` | writes to its personal scope (unchanged) |
   | `ClaimBearer`, service-account claim | writes when its declared permissions grant `Write` on the gate's surface (**new**: it used to write unconditionally) |
   | `ClaimBearer`, any other claim | refused (**new**: a share-link holder used to write) |
   | `PublicationReader` | refused |
   | `AnonymousSession` | not refused by the gate; the handlers that need a persistent scope refuse it as before |

2. **The surfaces a service account declares.** `WriteGate.Surface` holds the platform's names:
   `_platform.config`, `_platform.user_schemas`, `_platform.feature_flags`, `_platform.maintenance`,
   `_platform.data_migrations`, `_platform.module_visibility`, `_platform.jobs`, `_platform.data_sources` and
   `_platform.model_execution`. Form authoring is `_platform.forms` (`FormApiHandler.WriteSurface`) and AI settings
   `_platform.ai_settings` (`AISettingsHandler.WriteSurface`). `Write` or `Admin` on the name admits the account.

3. **Refusal wording.** A refused team member reads the message it always read. A user-schema refusal now reads
   "Only team owners and admins can author schemas. Your role: …" where it read "Owner/Admin role required to author
   schemas".

## Do this

A service account that writes through one of these APIs: add `Write` on the surface's name to its declared
permissions (the service-account admin screen, or `IServiceAccountApi`). Until it does, its writes are refused with
"This service account cannot …: it does not declare Write on '<surface>'."

A share-link holder that wrote through one of these APIs: sign in. Nothing else grants it the write.

A consumer handler with its own Owner/Admin gate: call the shared function rather than matching `Subject` with a
wildcard arm.

```fsharp skip=fragment
let ensureWriteAllowed () =
    WriteGate.requireDescribed (WriteGate.teamsOf ctx) "billing.settings" "change billing settings" accessContext
```
