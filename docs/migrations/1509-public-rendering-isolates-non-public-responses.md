# Migration — Phase 1509: public rendering isolates non-public responses, escapes JSON-LD and restricts previews

> **Valid as of SDK 0.50.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in behaviour. Four members are added to the public surface (`InMemoryRenderCache(capacity)`,
`InMemoryRenderCache.Capacity`, `InMemoryRenderCache.DefaultCapacity`, `InMemoryRenderCache.createBounded`); no
signature changes. Two defaults change, and a deployment that relied on either must act.

## What changes

1. **A page whose audience is not `Public` is never cacheable.** Every response the page handler serves for an
   `Authenticated`, `ScopeGated`, `ClientGated` or `Publication` page — `200`, `304`, `401`, `403` or the sign-in
   redirect, with or without a render cache or conditional-GET — carries `Cache-Control: private, no-store` and
   `Vary: Cookie, Authorization`. Before, the cached and conditional-GET paths sent the page's shared-cache policy
   (`public, max-age=…`), so a CDN in front could serve one principal's page to the next visitor. Public pages are
   unchanged.
2. **The audience gate runs before a cold miss renders or stores.** Under a cacheable default policy
   (`withRenderCacheDefaultPolicy (Cache …)`) the coalesced miss used to render and store the page for whoever won
   the single flight, then gate each caller. A refused caller now renders nothing and stores nothing; an admitted
   caller whose flight a refused one won renders for itself.
3. **A render is cached only in its principal's partition.** Anonymous requests share the `"public"` partition, as
   before. A publication reader (which holds no scope) now caches under `publication-reader:<id>`, and a share-token
   bearer under `claim-bearer:<scope>`, where both used to land in `"public"` or a bare claim-scope id. Existing
   entries under the old keys are no longer read; they expire on their TTL or go with the next `PurgeSlug`.
4. **`InMemoryRenderCache` is bounded.** `InMemoryRenderCache.create ()` holds at most `DefaultCapacity` (1,000)
   entries and evicts the least recently used. A site with a larger working set composes
   `InMemoryRenderCache.createBounded <n>`.
5. **JSON-LD cannot close its element.** `PageHeadInjection` writes every `<` in a `head:jsonld` payload as `<`,
   so a payload carrying `</script>` stays data. Valid JSON parses to the same value.
6. **Minting a preview link needs the role, stated (breaking).** `ContentPreview.canMintPreviewLink` used to admit
   every authenticated caller in a deployment that had configured no module permissions. The new default: a
   platform admin, or a caller that HOLDS the `content:can-approve` role — a module permission of that name with at
   least one permission, or an identity-provider role of that name (`TokenRoles`). A deployment with no RBAC grants
   the role to nobody, so its editors cannot mint until they are granted it.
7. **A preview link reads in its own scope, under the page's audience (breaking).** `/preview?token=…` reads the page
   through `GetPageInContext` as the claim's bearer, so a scoped draft is found in the claim's scope and in no
   other, and the page's audience must admit the claim: `Public` and `Authenticated` pages preview; a `ClientGated`
   page previews only when its relationship is the claim's scope (never the attributed handle); a page restricted
   to roles or to publication readers answers `403`. Preview responses stay `noindex` and `no-store`.

## What to do

- **CDN in front of gated pages.** Nothing to configure; confirm the edge honours `private` / `no-store`. Purge any
  gated page the edge already holds.
- **Editors mint preview links in a deployment without RBAC.** Grant the role: add `content:can-approve` to the
  editors' module permissions, or map an identity-provider role or group to it through `ClaimMapping`. Platform
  admins mint without it. A deployment using another guard name calls `mintPreviewLinkWithGuard <name>`, which
  applies the same rule to that role.
- **Preview links to role-restricted or publication pages.** These now answer `403`. Preview such a page as `Public`
  or `Authenticated` while it is a draft, or have its readers read the published page.
- **Large single-instance sites.** If the hit rate falls, compose `withRenderCache (InMemoryRenderCache.createBounded
  <n>)`; multi-replica deployments should use `BlobRenderCache` as before.
