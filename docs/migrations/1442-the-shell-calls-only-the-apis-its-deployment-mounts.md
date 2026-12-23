# The shell calls only the APIs its deployment mounts

> **Valid as of SDK 0.53.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

A deployment that does not serve the notification stream, or the platform library, gets no request for
either and shows no failure for it.

- **The notification stream** opens only once the server says it serves one. `PlatformInfo` gains
  `NotificationsMounted`, advertised from the same predicate that mounts `/api/notifications`
  (`BuildRouteHandlers.notificationsMounted`: notifications are on). While the shell waits for that
  answer nothing is opened; where it is `false` nothing ever is, and local notices
  (`NotificationClient.publishLocal`) still reach every listener. Where the answer cannot be read, the
  stream opens as before.
- **Module and tier APIs.** `AccessibleModulesResponse` gains `ServedApis`: the route type names of the
  typed APIs the deployment serves to this user. It names every API a module records with
  `ServerModule.withGuardedApi` whose route guard admits the user (the module permission, not the team's
  navigation exposure: a platform admin viewing a team that hides a module is still named its API), and
  every API a composed forge tier mounts. The platform's own APIs, mounted in every deployment, are not
  listed. `None` means not known: a module composes a raw `ServerModule.withHandlers` route, the
  deployment appends a handler of its own to `ServerApp.Handlers`, to `ComposeExtensions.Handlers` or
  through `Contribution.routes`, the routes were composed without `ServerApp`, or the caller is not signed in to a
  deployment that requires it. The shell's first module init now waits for this answer, as it waits for
  the configs and the flags.
- **Described routes.** `ComposeExtensions` gains `Described`: the handlers appended with what they serve
  (`DescribedHandler`, the handler and the remoting API record types it answers). Append them with
  `ComposeExtensions.addHandlers` or `Contribution.describedRoutes`, which keep `Handlers` in the same
  order. Every forge tier and companion appends its routes this way, so composing one leaves the answer
  definite.
- **A module asks its context.** `ClientModuleContext` gains `ServedApis`, and
  `ClientModuleContext.serves (nameof IMyApi) ctx` answers `ApiServed.Served`, `NotServed` or
  `NotKnown`. The Knowledge Base's Platform Library page and the platform knowledge admin use it: where
  the library is not served they neither read nor listen, and say "No Platform Library is available
  here." in a neutral notice; where it is not known they ask, and a 404 is read as "none here".

## What breaks, and the edit

Each is a record gaining a field or a function gaining a parameter. A record built with `{ … with … }`
from an existing value compiles unchanged.

| Was | Now |
|---|---|
| `{ RequiresAuth = …; FileManagementMounted = … } : PlatformInfo` | add `NotificationsMounted = …` |
| `{ Managed = …; Accessible = …; VisibilityProfile = … } : AccessibleModulesResponse` | add `ServedApis = None` |
| a `ComposeExtensions` literal | add `Described = []`, or start from `ComposeExtensions.empty` |
| a match over `ContributionKind` | add a `DescribedRoutes` case beside `Routes` |
| a `ClientModuleContext` literal | add `ServedApis = None`, or start from `ClientModuleContext.empty` |
| `KnowledgePlatformLibraryMessages` in a translated catalog | add `NotServed` |
| `PlatformApiHandler.platformInfoApiHandler config fileApiMounted` | `… fileApiMounted notificationsMounted` |
| `PlatformKnowledgeAdminUI.init ()` | `PlatformKnowledgeAdminUI.init ctx` |

## A module of your own

A module whose API a deployment may leave out reads its context before it asks:

```fsharp skip=fragment
let init (ctx: ClientModuleContext) =
    match ClientModuleContext.serves (nameof IReportsApi) ctx with
    | ApiServed.NotServed -> { empty with Offered = false }, []
    | ApiServed.Served
    | ApiServed.NotKnown -> empty, [ Then(LoadReports(Start())) ]
```

To have the answer name your API, record it with `ServerModule.withGuardedApi`. A module that mounts a
raw route with `ServerModule.withHandlers` makes the deployment's answer "not known", because the server
cannot read what such a route serves. So does an application-level handler appended raw; describe it
instead:

```fsharp skip=fragment
app
|> ServerApp.addContribution (
    Contribution.describedRoutes owner [
        DescribedHandler.makeApi reportsApi // named as IReportsApi
        DescribedHandler.route (route "/reports/export" >=> exportHandler) // serves no remoting API
    ]
)
```
