# A report subscription can be addressed to an audience

> **Valid as of SDK 0.45.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core, ToolUp.Platform.Server, ToolUp.Reporting.Core, ToolUp.Reporting.Server,
ToolUp.AuthProviders.EntraDirectory and ToolUp.AuthProviders.GoogleDirectory, the next release. The class is
**breaking**: three subscription records and two dependency records gain a field, a union gains two cases,
`ReportSubscription.validate` takes one more argument, and the run audit record gains a field. A subscription that
names its recipients sends exactly what it sent before.

**Affected:** code that builds `ReportSubscription`, `NewReportSubscription`, `StandingReportSubscription`,
`ReportSubscriptionJobDeps`, `ReportSubscriptionApiDeps` or `SubscriptionRunAudit` with a record expression, matches
`SubscriptionError` exhaustively, or calls `ReportSubscription.validate`.

## What an audience does

`Audience = Some { Role = "board"; OperationalRecipientUserIds = [ "u-ops" ] }` addresses a subscription to the readers
holding a role, in place of `RecipientUserIds`. At every send the run reads the role's members afresh: the members of the
directory groups mapped to the role, read through the composed `IAudienceDirectory`, and the holders of the role's
in-platform reader grants in the subscription's scope. A reader who left the role is not sent the report, and one who
joined is. Nothing is cached, so no earlier list is ever used.

The addresses the directory returns are lent to the address book for that one send (`RunScopedAddresses`) and are stored
nowhere. The run and its audit record carry the audience and the number of readers reached, never an address.

- **The directory cannot be read:** nothing is sent and the run is retried. After the final attempt the failure notice
  goes to the operational recipients.
- **The role has no member with an address:** nothing is sent and the run is skipped with a warning that names the
  audience.
- **A failure notice** goes to `OperationalRecipientUserIds`, never to the audience. With none, the failure shows on the
  job and in the audit trail only.

## Adopting it

One map serves both sign-in and audiences. The groups a subscription's audience is read from are the ones the
deployment's sign-in maps to the reader role (`ClaimMapping.GroupAliases`):

```fsharp skip=fragment
let audiences =
    SubscriptionAudiences.ofGroupAliases
        claimMapping.GroupAliases
        (EntraDirectory.createAudience EntraDirectoryConfig.defaults)   // or GoogleDirectory.createAudience secrets config

// The SAME value on the job deps and the API deps; composition refuses two different ones.
let jobDeps = { jobDeps with Audiences = Some audiences }
let apiDeps = { apiDeps with Audiences = Some audiences }

// A subscription addressed to the board.
{ newSubscription with RecipientUserIds = []; Audience = Some { Role = "board"; OperationalRecipientUserIds = [ "u-ops" ] } }
```

To count in-platform reader grants as well, set `Grants = Some(grantStore, userDirectory)` on the value. Entra needs the
application permission `GroupMember.Read.All`. Google needs the scope `admin.directory.group.member.readonly` on the
domain-wide delegation. Each companion's README gives the steps.

## What existing code changes

| Was | Now |
|---|---|
| a subscription record expression | add `Audience = None` |
| a `ReportSubscriptionJobDeps` or `ReportSubscriptionApiDeps` expression | add `Audiences = None` |
| `ReportSubscription.validate registry scopeId …` | pass the `SubscriptionAudiences option` after the registry |
| a `match` on `SubscriptionError` | add `RecipientsAndAudience` and `UnknownAudience(audience, reason)` |
| a `SubscriptionRunAudit` expression | add `Audience = None` |

## Refused where an audience cannot be read

A subscription carries exactly one of `RecipientUserIds` and `Audience`. Create, update and a standing subscription's
start refuse the following:

- **Neither:** `NoRecipients`.
- **Both:** `RecipientsAndAudience`.
- **An audience that cannot be read:** `UnknownAudience`. This covers a blank role, a deployment that composes no
  `IAudienceDirectory`, and a role mapped to no directory group.

The start refuses with `InvalidStandingSubscription(key, …)`.

## What stays the same

A subscription stored before this release reads back unchanged, with no audience, and sends to its recipients as before.

## The composition profile

`server-app-host` 7.17 carries the same addressing on `standingSubscription`:

- `audience`, a reader role that a `publication` page of the composition names in its `readers`;
- `operationalRecipients`, beside the audience.

Each is refused when misplaced, as [`spec/composition-profile.md`](../../spec/composition-profile.md) sets out in §P4.48,
§P4.104 and §P4.105.
