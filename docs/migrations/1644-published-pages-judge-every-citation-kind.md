# Migration — Phase 1644: published pages judge every citation kind

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking, in source and in behaviour. `PublicationRead.latestNarrative` and
`PublicationRead.narrativeById` take the citation gate, `(ICitationDisclosureGate * ResolvedScope option) option`, where
they took the fact disclosure gate. `PublicationNarrative.Withheld` carries `(reference * CitationVerdict) list`, where
it carried `(factId * policyRef) list`. `latestNarrativeIn` and `narrativeByIdIn` keep their signatures. A narrative
that cites a calculation, a forecast, a modelled fact, a view point, a knowledge passage or a session commitment is now
judged by the authority that owns that kind, so it is served to a reader that authority admits and withheld from one it
refuses.

## What changes

A publication page's read passes every citation its narrative carries to the composed `ICitationDisclosureGate`, at
`FactNarrativePublication`, in the publishing scope, with the reader as the principal. Before this release it passed
every reference to the fact disclosure gate as if it were a Fact id. The fact gate knows no `calc:`, `fcst:`, `mfact:`,
`view:`, `knowledge:` or `session:` reference, so a narrative citing one was withheld from every reader, even a reader
the kind's own rule admits. A hand-composed `IFactDisclosureGate` that admitted an id it did not know served such a
narrative with the citation unjudged; that is no longer possible, because no fact gate is asked about another kind.

The narrative is served only when every citation it carries is `Disclosable`. It is withheld whole when any citation is
refused by its gate, is of a kind no resolver is composed for, has no verdict from the gate, or does not read as a
citation of any kind. It is also withheld when the publishing scope did not resolve, or resolved to another scope.

| Composition | A Fact | Any other kind | A narrative citing nothing |
|---|---|---|---|
| the fact tier (`ICitationDisclosureGate` registered beside its grounding gate) | judged by the disclosure gate | judged by its kind's resolver; withheld when none is composed | served |
| an `IFactDisclosureGate` and no citation gate | judged by that gate (`CitationDisclosure.ofFactGate`) | withheld: no resolver for the kind | served |
| no gate | withheld under `no-disclosure-gate` | withheld under `no-disclosure-gate` | served |

Every outcome writes its audit row as before. A withholding row names each citation as the algebra writes it: a
Fact's bare id, or `<kind>:<id>` for any other kind, with the policy or the reason
(`CitationDisclosure.describe`). It never names a value. For a Fact the detail reads as it did before:
`fact-rev (policy Restricted:board-only)`.

## What to do

- **A page served through `DeclaredPages`, `latestNarrativeIn` or `narrativeByIdIn`.** Nothing to change in code. The
  read now uses the `ICitationDisclosureGate` the fact tier registers, and falls back to the composed
  `IFactDisclosureGate` through `CitationDisclosure.ofFactGate`. Compose the resolvers for the kinds your narratives
  cite; a kind without one is withheld.
- **A direct call to `latestNarrative` or `narrativeById`.** Pass the citation gate. To keep judging Facts alone with
  the gate you passed before, wrap it:

  ```fsharp skip=fragment
  PublicationRead.latestNarrative
      store
      (Some(CitationDisclosure.ofFactGate factGate, publishing))
      events
      audience
      slug
      tag
      reader
  ```

  With a fact gate wrapped this way, every non-fact citation is withheld (`KindUncomposed`).
- **Code that reads `PublicationNarrative.Withheld`.** Each entry is now the reference and its `CitationVerdict`. A Fact
  refused under a policy reads `"fact-id", CitationVerdict.Withheld "policy-ref"`. A citation with no gate composed
  reads `CitationVerdict.Withheld FactDisclosureVerdict.NoDisclosureGateRef`. Use `CitationDisclosure.describe` where
  you printed the pair.
- **A deployment whose published narratives cite non-fact kinds.** Before this release those pages were withheld from
  everyone. They are now served to the readers each kind's rule admits. Check that each kind's rule is the one you
  mean to publish under before you take the release.
