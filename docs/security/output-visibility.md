# Team output visibility

A team can limit who sees the output its modules publish — to the whole team, to the team's admins, or
to platform admins. These are the same three levels as [conversation
visibility](../ai/conversation-visibility.md). Phase 896 added this, and it adds nothing else.

## Two axes, deliberately separate

| Axis | Decides | Where it is enforced |
|---|---|---|
| **Module permission** | whether a user may **use** a module: open it, call its API, have the assistant call its tools | the module permission map (`AccessContext.ModulePermissions`), per route and per tool |
| **Team output visibility** | who may **see** the restricted output a module published into the team | the disclosure gate, at every egress door |

**The asymmetry is intended.** A user may be allowed to see a module's published output without being
allowed to use the module. Assistant tools are filtered by module permission. Retrieval, fact queries,
exports and the browse surface serve published output to the team, whatever the viewer's module
permissions are. This is the documented behaviour, not a gap. Do not "fix" it by adding a
module-permission check to a fact door: the operator decided against that restriction, and a test pins
the current behaviour.

## What a level covers

The module says what is publishable, and the team says who sees it. A module classifies each fact it
publishes with one of the three disclosure classes. The team's output level applies to one of them:

| Disclosure class | Who sees it |
|---|---|
| `Surfaceable` | every viewer the scope admits. The team level does not apply. |
| `Restricted policyRef` | viewers that the deployment's policy **and** the team's output level both admit |
| `Internal` | nobody, at any door |

The rule is `TeamOutputVisibility.canSee` (`ToolUp.Platform.Core`), and it is the only place the rule
is written:

| Level | Who sees a `Restricted` fact |
|---|---|
| `TeamVisible` | every viewer the scope admits (the default, and the behaviour before Phase 896) |
| `TeamAdmins` | the team's `Owner` and `Admin` roles |
| `PlatformAdmins` | holders of `PlatformRole.PlatformAdmin` |

An unknown policy still denies. When the deployment has registered no `DisclosurePolicy` for a fact's
`policyRef`, the fact is withheld from every viewer, platform admins included.

## The viewer is resolved, never supplied

`DisclosurePolicyResolver` (`policyRef -> surface -> bool option`) sees no viewer, so on its own it can
only show a restricted fact to everyone or to no one. `ViewerAwareDisclosurePolicyResolver` sits beside
it and also receives a `DisclosureViewer`: the viewer's team role, whether they are a platform admin, and
the team's output level. The existing resolver type is unchanged. A composition that supplies only the
existing resolver decides exactly as before.

The **gate** builds the `DisclosureViewer`. No door builds it, and no door's arguments feed into it:

- **An HTTP request.** The viewer is the one that scope resolution stamped on the request. The
  `principal` argument that a door passes to the gate is still recorded in the audit row, but it has no
  effect on the decision.
- **An assistant turn.** The turn runs on the chat worker, where the request's ambient context does not
  flow. The turn re-establishes the viewer from the request items it carried forward.
- **A job, a webhook, or a sweep over a carried scope.** There is no viewer, so the check runs as the
  **least-privileged viewer**: no team role and not a platform admin. That viewer sees exactly what
  `TeamVisible` admits and nothing more.
- **A door that reaches a wider audience than the requester.** This applies to publishing a narrative,
  to a webhook and to a peer answer. The door is judged for the least-privileged viewer, so publishing
  cannot widen who sees restricted output. Retrieval, tool results, exports and browsing reach the
  person who asked, so they are judged for that person.

A team role is looked up only when the level is narrower than `TeamVisible`. If the team's level cannot
be read, every `Restricted` fact is denied under `team-output-visibility-unreadable`.

## Stored with the conversation level, under the same rules

A team's output level is stored in the same per-team policy record as its conversation level: the same
blob, updated by the same guarded read-modify-write, and under the same change rules. Since Phase 936
the record, its store (`TeamPolicyStore`) and everything below belong to the platform tier
(`ToolUp.Platform.Core` and `ToolUp.Platform.Server`), not to the AI assistant. A deployment that
composes facts without the assistant therefore honours each team's choice, and its owners can set it.

- The deployment sets the default and the allowed levels:
  `FactsComposeOptions.TeamOutputVisibility` (`TeamOutputVisibilityDeclaration.create defaultLevel allowed`).
- Only the team `Owner` changes the level, and only within the allowed set. Only a platform admin can
  select `PlatformAdmins`, or change away from it.
- A narrower level applies at once, because every fact is re-checked at every door on every read.
- Every change is audited as `Custom:TeamOutputVisibilityChanged` and names who made it, the old level
  and the new level.
- `TeamOutputVisibilityApi` (`ToolUp.Platform`) reads and sets the level for the caller's active team.
  The platform mounts it in every deployment. Until the axis is composed it answers `Enabled = false`
  and refuses a change.

```fsharp skip=fragment
ServerApp.empty
|> ServerApp.withStorage blob
|> FactsCompose.withOptions {
    FactsComposeOptions.defaults with
        TeamOutputVisibility = Some(TeamOutputVisibilityDeclaration.create TeamVisible [ TeamVisible; TeamAdmins ])
}
|> ServerApp.run
```

A team that has never chosen a level stores nothing new, so its record is byte-identical to one written
before Phase 896. The record keeps its original blob name, `team-policies/ai-conversation-visibility.json`,
so records written before Phase 936 read back unchanged. The gate reads each team's level through
`ITeamOutputVisibilitySource`. `FactsComposeOptions.TeamOutputVisibility` registers the platform's source over the record
unless the deployment registered its own. With no source at all, every team is at the deployment default.

The declaration is projected onto the composition manifest as the knobs `TeamOutputVisibility.Default`
and `TeamOutputVisibility.Allowed`, which the composition inspector shows. It is not on `/dev/inspect`,
which reports `ServerConfig` rather than the manifest. The move is described in
[the Phase 936 migration note](../migrations/936-team-policy-record-platform-tier.md).

## Where a team sees and sets it

Phase 942 gives the API a client. It adds no API of its own: both pieces below call
`TeamOutputVisibilityApi` and show what it returns.

- **The owner's control** is the **Output visibility** tab of the platform's team configuration page
  (`TeamConfigUI`, the `_sdk.TeamConfig` built-in). That page is in every authenticated deployment, so
  a deployment that composes facts without the AI assistant reaches it. The AI settings page, which
  holds the conversation level, is there only with the assistant. The tab shows the level in force,
  each allowed level with a sentence on who sees restricted output at it, and a choice for each level
  in the caller's `Selectable`. A level the server did not offer this caller is shown but disabled. A
  team admin who is not the owner sees the level and is told only the owner can change it. A refused
  change shows the server's refusal word for word, for example a level outside the allowed set or one
  that would leave conversations wider than output.
- **When the axis is not composed**, the tab says so and offers nothing to choose. Outside a team
  scope it says the level is set per team.
- **The member-visible notice** is one line at the top of the fact browse **Tables** page
  (`TeamConfigUI.TeamOutputVisibilityNotice`). It says who sees the team's restricted output, and its
  tooltip says where the level is set. Every member reaches that page, while the configuration page is
  for team owners and admins. The notice says nothing when the axis is not composed, because nothing
  is narrowed then. This matches the line Phase 859 shows for conversations, under the conversation
  composer.

Every string is in the message catalog (`TeamConfigMessages`, the `OutputVisibility*` and
`OutputLevel*` fields), so a translation covers the tab and the notice like the rest of the page.

## The one coupling: conversations can quote output

An answer in a conversation can quote a restricted fact. Suppose output is limited to team admins and
conversations are visible to the whole team. A member could then read an admin's answer and see a fact
they cannot see directly.

The control is a check that runs when the team's **output level or conversation level changes**. It
refuses a combination in which the conversation level admits a member that the output level does not,
and the refusal names both levels. The levels do not form a chain: `TeamAdmins` and `PlatformAdmins`
each admit someone the other does not. The allowed combinations are therefore an equal pair, or any
conversation level with `TeamVisible` output. To narrow output, first narrow conversations to the same
level. The deployment's two defaults are checked the same way at startup.

The check applies only where conversations exist, which means where the AI assistant is composed. The
assistant registers its conversation declaration whenever it is composed. A facts-only deployment has
no conversations to quote output in, so neither the change check nor the startup check applies there.

Citations are **not** re-checked when a conversation is opened. Doing that would be the complicated
control, and it is deliberately not offered.

## A population answer says nothing about a member the viewer cannot see

A population query answers about many facts at once: a ranking, a count, and the minimum, maximum and mean of
the values. Each of those is a statement about every member it covers, so the disclosure gate judges every
rankable member of the matched population, not only the members the answer ranks. A member whose value
carries no single magnitude (a category, a range, a recorded absence) is counted and never ranked, and
contributes to no magnitude and no threshold, so it is not judged. The read is
`JudgedPopulation.read` (`ToolUp.Facts.Server`), and the population tool, the answer planner and the browse
surface's ranked page all use it. When any matched member is withheld from the viewer:

| Part of the answer | What the viewer gets |
|---|---|
| `value_at_least` / `value_at_most` | refused, naming the reason. A count that moves with a threshold over one withheld member reveals its value in a binary search. |
| Minimum, maximum, mean | withheld (`null`), with the reason. Any one of them can be the withheld value, and a mean narrows the rest. |
| Ranked members | the members the viewer may see. A withheld member is never named. |
| `withheldCount` | how many rankable matched members are withheld, counted over the whole population the non-value filters match. It does not depend on top-k, ordering or a value threshold, so it is no oracle. `withheldCountCovers` says `population`. |
| `factCount` | the number of matched members, as before |

A population of up to 1,000 rankable members with none withheld answers exactly as it did before the gate
judged the whole population.

**More members than one read can judge.** The gate judges at most 1,000 rankable members (`MaxTopK`) per
read. When the matched population is larger, the members beyond that cannot be judged, so the answer
assumes one of them may be withheld: a value threshold is refused, every magnitude is withheld with its own
reason, and `withheldCount` covers only the ranking (`withheldCountCovers` says `ranking`). Narrow the path
filter to bring the population inside one read.

**The budget is drawn.** Where declassification budgets are composed, each judged member draws on them once
per read, as a point read of that fact would. The threshold path re-reads the store but reuses the first
read's verdicts, so it neither charges nor audits a member twice. The magnitudes and a threshold count are
releases of information about each value, and judging them without charging would make an aggregate an
unmetered way round the budget.

**What it still reveals.** The rank a visible member holds is its rank in the whole population, so a gap in
the ranks shows that a withheld member sits between two visible values, which bounds the withheld value by
its visible neighbours'. The bound is only as tight as the visible values around it, and the caller cannot
move them, but it is a bound, and it is the open residual on this path: the true-rank gap is kept because a
renumbered ranking would report the third-best as the second-best.

**What the read costs.** The read answers the query as asked first, without its threshold. When that answer
already holds every rankable member, nothing more is read. When it does not, and the population has no
more than 1,000 rankable members, the population is read whole to be judged, so an answer of ten over a
population of 800 reads 810 facts. A population larger than that is not read past the answer. The browse
page's withheld count covers its own window, as before.

The coverage narrative states existence only: it records the subject and member counts of a population and
none of its magnitudes, whether or not a member is withheld.

## Deliberately not offered

- **Job roles.** The three levels are the only vocabulary.
- **Per-user grants.** No single user can be granted access above the level.
- **Per-column audiences.** A level covers all of the team's restricted output, not individual fields.
- **Row-level restriction inside a team.** To separate regions, create a team for each region and add
  the same modules to each team. Knowledge and fact scopes are already keyed by team.
- **Re-checking citations on open.** See the coupling check above.
