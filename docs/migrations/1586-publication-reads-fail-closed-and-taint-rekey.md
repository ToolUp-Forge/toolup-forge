# Migration — Phase 1586: a publication's narrative read fails closed, and the id migration moves the taint index

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in behaviour. One member is added to the public surface (`PublicationRead.NoDisclosureGateRef`);
no signature changes. A deployment that composes no fact-disclosure gate and serves publication pages whose
narratives cite facts must act.

## What changes

1. **With no disclosure gate composed, a publication narrative that cites a fact is withheld.**
   `PublicationRead.latestNarrative` (and `latestNarrativeIn`, which reads the gate from the composed services)
   serves a narrative only when every fact it cites has an affirmative verdict at `FactNarrativePublication`.
   Before, a `None` disclosure argument skipped the check and served every narrative unchecked, whatever its facts'
   classification. Now every cited fact is denied under the policy ref `PublicationRead.NoDisclosureGateRef`
   (`"no-disclosure-gate"`): the read answers `PublicationNarrative.Withheld`, naming each fact, and the publication
   audit records a `withheld` row whose detail names the facts and that policy ref, never a value. A narrative that
   cites no fact needs no gate and is served exactly as before. A composed gate decides exactly as before.
2. **`toolup facts migrate --ids` moves a PostgreSQL scope's disclosure-taint nodes with its rows.**
   `FactStoreMigration.migrateIds` re-keyed `<table>` only: each re-keyed fact's node stayed in `<table>_taint`
   under the old id, and the new id had none until a later read recorded one from the payload. Now, in the same
   transaction as the rows, each node moves to its fact's new id, each `fact:<id>` input a node names follows the
   fact it names, and the node of a duplicate row the migration drops joins the node kept under its id. No node is
   left under an id the table no longer holds, and the taint walk answers every fact as it did before the move.
   A dry run moves nothing, a second run changes nothing, and a schema without the taint table is unaffected.

## Why the read fails closed (GP 11 and GP 13)

The read's comment called the old behaviour GP 13: no gate composed, so no classified facts to deny. GP 13 is about
cost: an optional subsystem a deployment does not compose costs it nothing. That still holds. No gate is built, no
check runs and nothing is allocated; the read only declines to serve what it cannot clear. Whether a fact may leave
is a disclosure decision, and only the gate can make one. The gate itself denies a fact it gives no verdict for, and
the scheduled e-mail digest withholds every cited figure under the same `no-disclosure-gate` ref when no gate is
composed, so this door now agrees with both.

GP 11 asks that a new feature default to the prior behaviour. This change does not add a feature. It closes a
default that served a restricted fact to a publication reader, and a security default that fails open is not a
behaviour to preserve. The cost falls only on the deployment that both serves fact-citing narratives on a
publication page and composes no gate. That deployment was already serving every cited fact unchecked.

There is no separate "public only" opt-in. Without a gate nothing can tell a restricted citation from a public
one, so an assertion that still refuses restricted citations would have to refuse every citation, and the default
already does that. The explicit decision is to compose the gate.

## What to do

- **Publication pages whose narratives cite facts.** Compose the fact tier's disclosure gate (the fact tier
  registers `IFactDisclosureGate` when it is composed), with the policies its facts are classified under.
  A narrative whose facts are all disclosable at `FactNarrativePublication` is served again.
- **Publication pages whose narratives cite no facts.** Nothing changes.
- **Code that inspects `PublicationNarrative.Withheld`.** A pair whose policy ref is
  `PublicationRead.NoDisclosureGateRef` means no gate was composed, not that a policy denied the fact.
- **PostgreSQL fact stores not yet moved onto the canonical frame.** Run `--ids` as before. The taint index moves
  with the rows, so no read afterwards has to record a node.
- **PostgreSQL scopes an earlier release already moved.** The old nodes are still under their pre-migration ids.
  Leave them. A fact recorded since then by a read has a node whose `fact:` inputs may still name a moved fact by
  its old id, and the old node is what that input resolves to. Removing them would drop that taint.
