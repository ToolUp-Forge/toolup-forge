# LDAP sign-in answers uniformly and is throttled

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What moved.** The LDAP provider (`ToolUp.AuthProviders.LdapActiveDirectory`) now answers every credential the directory did not accept with one message, `the directory did not accept the presented credentials`, whether the login name is unknown, ambiguous, the password is wrong, or the attempt was throttled. The cause goes to the server log and the per-cause `toolup.auth.validate.*` counters; the audit class stays `credential_not_recognised`.

It also throttles failed sign-ins in process: 3 per login name and 10 per source address within 15 minutes (`LdapConfig.MaxFailuresPerUsername`, `MaxFailuresPerSource`, `ThrottleWindowSeconds`). A throttled attempt never reaches the directory.

`LdapConfig.DefaultCacheTtlSeconds` (and so `LdapConfig.defaults` and the `TOOLUP_LDAP_CACHE_TTL_SECONDS` fallback) drops from 300 to 30 seconds.

**The consumer edit.**
- Code or tests matching the old reason texts ("no directory user matches the presented username", "the directory rejected the presented credentials") match the new single message instead.
- A deployment that relied on the five-minute cache sets `CacheTtlSeconds = 300` (or the environment variable) explicitly.
- A service account that legitimately fails more than 3 times in 15 minutes is refused until the window ends; fix the stored password. Behind a proxy, enable forwarded headers so the per-source cap counts the client, not the proxy.
