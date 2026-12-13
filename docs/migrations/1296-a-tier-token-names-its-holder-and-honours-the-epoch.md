# Migration — a tier token names its holder and honours the epoch

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. `Cookie.issue` is removed, `Token.validateWithEpoch` and
`Cookie.resolveFromRequestWithEpoch` now refuse a legacy token, and `ValidateError` gains two cases.

**Consumer action:** if you issue tier cookies, replace `Cookie.issue` with `Cookie.issueFor`; if you
resolve them with the epoch check, expect every legacy cookie still in the wild to resolve to
`Anonymous` until the holder is issued a bound one.

## Why

A legacy `tier.exp.sig` token names no holder: the cookie value a paying user holds worked for anyone
who copied it until it expired. And because it carried no subject, `validateWithEpoch` had no epoch to
look up and let it through, so a token issued through `Cookie.issue` could not be revoked.

## What moved

- `Cookie.issue` is **removed**. `Cookie.issueFor config ctx tier subject epoch lifetimeSeconds secret`
  is the one issuing function and mints the subject-bound form (it already existed).
- `Token.validateWithEpoch` returns `Error UnboundToken` for a legacy token and never calls the lookup.
  There is no lenient mode: a token that names no subject cannot be reached by an epoch, so accepting
  it for any period would leave that period unrevocable.
- New `Token.validateForSubject lookup presentedSubject now token secret` and
  `Cookie.resolveFromRequestForSubject config ctx now secret lookup presentedSubject`: as the epoch
  validators, and the token must have been issued to `presentedSubject` (ordinal compare), else
  `Error SubjectMismatch` / `None`. Use these wherever the requesting subject is known (a signed-in
  user), so a copied cookie resolves to nothing for everyone but its holder.
- `ValidateError` gains `UnboundToken` and `SubjectMismatch`, appended at the end; a `match` over it
  that is exhaustive needs the two cases.
- `Token.mint`, `Token.validate` and `Cookie.resolveFromRequest` (the epoch-unaware path) are unchanged
  and still accept a legacy token. They are bearer-only: do not resolve entitlement through them.

## Upgrading a deployment with legacy tokens in the wild

There is no cut-over window in the library. Legacy cookies stop resolving the moment the deployment
runs this version through an epoch-aware path, so the holders fall back to `Anonymous` until a bound
cookie is issued. Order it so that this is brief:

1. Ship the issuing side first: replace `Cookie.issue` with `Cookie.issueFor` (stamping the subject's
   current epoch), and re-stamp on the next billing event or sign-in. A bound cookie still resolves
   through `resolveFromRequestWithEpoch`, so issuing can run ahead of the resolve change.
2. Then move the resolve path to `resolveFromRequestForSubject` / `resolveFromRequestWithEpoch`.
   Re-issue on sign-in so a holder with a legacy cookie gets a bound one at their next session.
3. Legacy cookies not re-issued lapse at their own `exp`, at most `Token.RecommendedMaxLifetimeSeconds`
   (24 hours) after the last issue if you followed that guidance.

Advancing a subject's epoch now invalidates every outstanding token for that subject, bound or not.
