# Migration — Phase 1748: the server says when security tokens are not in use

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. No public type, member or signature moves. Ships in the release after 0.52.0.

**Affected:** a deployment without security hardening (`NoSecurityHardening`, the default) whose app has a
sign-in. A hardened deployment, and an anonymous-only one, behave exactly as before.

## What changes

- **`GET /api/csrf-token` is always mounted.** Without hardening it answers `204 No Content`: no body, no
  `XSRF-TOKEN` cookie, `Cache-Control: no-store`. It used to be unmounted, so the client's boot request for a
  token was a 404. With hardening it answers as before: a token and the cookie, or 503 when it cannot mint one.
- **The client reads 204 as "tokens are not in use here".** The request guard attaches no `X-CSRF-Token`, does
  not wait for a token on a save, and does not log its `notoken` warning ("a state-changing /api request was
  dispatched without a CSRF token"), which a deployment without hardening used to log at its first save.
- **Every other answer keeps today's behaviour and today's warning:** a 404, a 503, any other failure, a
  network failure, or a success whose body carries no token. A save made while the token fetch is still in
  flight waits for it, up to 2 s as before, and carries the token on a hardened deployment.

## Mixed versions

| Server | Client | Result |
|---|---|---|
| new, no hardening | new | 204: no header, no warning |
| new, no hardening | older | 204 is not a token: no header, and the older `notoken` warning, as before |
| older, no hardening | new | 404: no header, and the `notoken` warning, as before |
| any, hardened | any | a token, as before |

The answer changes no check: `CsrfMiddleware` decides whether a token is required from the server's own
posture, exactly as before, so a client told 204 by mistake is refused, never let through.

## What to do

Nothing. A test or a health probe that expected a 404 from `/api/csrf-token` on an unhardened host now sees
204.
