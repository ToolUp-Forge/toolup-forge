# Migration — Phase 1777: the gated-page sign-in offers a different account

> **Valid as of SDK 0.55.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. A deployment that leaves the new setting unset answers every sign-in and refusal as before.

**Affected:** a deployment that composes the server-side sign-in (`OidcSsrSignIn`) for gated pages and whose readers
hold more than one account at the identity provider.

## What changes

- **`SignInPage.withAccountChoice label authorizeParameters`** (`ToolUp.AuthProviders.Oidc`). With it, `SignInPath`
  answers a page offering "Sign in" and `label` instead of redirecting at once. The first starts the sign-in as it is
  today; the second adds `authorizeParameters` to the authorize request.
- **The refusals lead back to that page.** "Try again" on the failure page opens it, and a signed-in reader whose
  browser navigation is refused gets a `403` page with a link to it. Any other request keeps the bare `403`.
- **`OidcSsrSignIn.registerWithPage page services config`** registers what `register` does, and the `403` page when
  `page` offers the choice. `withInteractiveSignInPage` calls it.
- **`InteractiveSignInRefusal`** (`ToolUp.Platform.Core`; `create`, `render`) is the registration the page handler reads
  for the `403` page. A sign-in other than `OidcSsrSignIn` can register its own.

`OidcSsrSignInConfig` and `InteractiveSignIn` are unchanged.

## What to do

Nothing, to keep the redirect. To offer the choice, compose the sign-in with a page that declares it:

```fsharp
let pages =
    OidcSsrSignIn.SignInPage.defaults
    |> OidcSsrSignIn.SignInPage.withAccountChoice "Use a different account" [ "prompt", "select_account" ]

app |> OidcSsrSignIn.withInteractiveSignInPage pages http signInConfig
```

A composition that calls `register` and `routesWithPage` itself replaces `register` with `registerWithPage`, passing the
same page to both; with `register` alone the choice page is served and the `403` stays bare.

Name the parameters your identity provider reads. A blank label, an empty list, a repeated name, a name the sign-in
sends itself, or one `AuthorizationEndpoint` already carries stops the boot with `ArgumentException`.

A test or probe that expects `302` from `SignInPath` sees `200` once the setting is on: follow the page's first link.

## Not covered

Signing out of the identity provider, and choosing between identity providers. The client shell has its own second
button (`OidcSecondaryFlow`).
