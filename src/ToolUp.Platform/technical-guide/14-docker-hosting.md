# ToolUp.Platform Technical Guide — 14. Docker Hosting

> Part of the **[ToolUp.Platform Technical Guide](../TECHNICAL_GUIDE.md)** — see the index for the full chapter list and document preamble.
> [← Prev: 13. Deployment Shapes](13-deployment-shapes.md) · [Index ↑](../TECHNICAL_GUIDE.md) · Next: _(none)_

---

Chapter [12](12-hosting-models.md) covered the serverless-front-door deployment shapes and [chapter 13](13-deployment-shapes.md) the pure-Kestrel deployment shapes partitioned via `ServerConfig.MultiInstance.ProcessProfile`. This chapter is the reference for **packaging a Kestrel deployment as a container** — the OCI image layout, the conventions the SDK assumes about the runtime environment, and the entry points each major container platform consumes.

The companion package is [`ToolUp.Hosts.Docker`](../../Hosts/Docker/README.md). It ships no `.fs` bridge code — the SDK already speaks HTTP via Kestrel; the container just runs the published binary. The deliverable is four template files (`Dockerfile.template`, `.dockerignore.template`, `healthcheck.sh`, `compose.yml.template`) that the consumer scaffolds via `dotnet new platformsdk-docker` or copies by hand.

## Image layout

The Dockerfile is a two-stage F# build. The SDK image (`mcr.microsoft.com/dotnet/sdk:10.0`) performs `dotnet restore` + `dotnet publish` against the consumer's solution; the runtime image (`mcr.microsoft.com/dotnet/aspnet:10.0`) carries only the published output, the `tini` init binary, `curl` for the healthcheck wrapper, and a non-root `app` user.

```text
┌─ Stage 1 build (sdk:10.0) ────────────────┐
│ /src/                                     │
│   ├─ *.sln, Directory.{Build,Packages}.props
│   ├─ global.json, nuget.config
│   └─ src/                                 │
│       └─ <Server-project>/...             │
│ dotnet restore  →  cached layer           │
│ dotnet publish  →  /app/publish/          │
└───────────────────────────────────────────┘
                  │
                  ▼ copy /app/publish
┌─ Stage 2 runtime (aspnet:10.0) ───────────┐
│ /app/                                     │
│   ├─ <Server>.dll                         │
│   ├─ <Server>.deps.json                   │
│   └─ ToolUp.Platform.*.dll, companions    │
│ /usr/local/bin/healthcheck.sh             │
│ /usr/bin/tini                             │
│ USER app  (uid 10001, no home)            │
│ EXPOSE 5000                               │
│ HEALTHCHECK → /health                     │
│ ENTRYPOINT  tini -- dotnet <Server>.dll   │
└───────────────────────────────────────────┘
```

The restore layer is cached separately from the publish layer so a source edit that does not touch a `.fsproj` / `.props` / `nuget.config` file re-uses the cached restore. Layer ordering matters: copying `src/` last in stage 1 maximises the cache hit rate during local iteration.

## Why `tini`

ASP.NET Core's `IHostApplicationLifetime` shutdown sequence — the path that flushes in-flight `IAuditSink` batches, drains the webhook dispatcher, closes the SSE notification channel — is triggered by `SIGTERM`. Linux's PID-1 signal-handling rules mean that a `dotnet` process running as PID 1 does **not** receive `SIGTERM` from `docker stop`; the kernel reserves PID-1 signal delivery for processes that opt in via `signal(2)` or `sigaction(2)`, which `dotnet` does not.

Without `tini` (or another init replacement), `docker stop` waits the grace period (default 10 seconds) and then falls through to `SIGKILL`. The SDK does not get a chance to flush. In-flight `IAuditSink` writes are lost; the webhook dispatcher's current batch is dropped; the `IEventStore` ledger may have appended an entry without its replication paired.

`tini` solves this with two responsibilities:

1. **Signal forwarding.** `tini` registers handlers for `SIGTERM` / `SIGINT` / `SIGHUP` and re-delivers them to the child `dotnet` process. The SDK then runs its normal shutdown sequence.
2. **Zombie reaping.** Child processes re-parented to PID 1 need a PID-1 reaper to `wait()` on them. No SDK component spawns subprocesses today, but Phase 9b background workers may grow this. `TINI_SUBREAPER=1` makes `tini` the subreaper.

If you choose to drop `tini`, the alternative is `--init` on `docker run` (Docker injects its own init shim) or `terminationGracePeriodSeconds: 60+` on Kubernetes plus an application-side `SIGTERM` handler that calls `IHostApplicationLifetime.StopApplication()`. Both are heavier than baking `tini` into the image.

## Non-root by convention

The runtime stage creates an `app` user with uid/gid 10001, no login shell, and no home directory. The `WORKDIR /app` and `COPY --chown=app:app` lines transfer ownership before the `USER app` switch, so the dotnet process runs unprivileged from the first byte of execution.

Every major container platform accepts non-root images:

| Platform                        | Non-root supported? | Notes |
|---------------------------------|---------------------|-------|
| Azure App Service Linux (container mode) | Yes              | The platform's reverse-proxy ingress runs root-side; the container itself is unprivileged. |
| GCP Cloud Run                   | Yes              | Cloud Run mandates non-root for second-gen execution environment. |
| AWS ECS Fargate                 | Yes              | Task role binds at platform level; container user can be anything. |
| AWS Lambda container images     | Yes              | Lambda's bootstrap runs unprivileged regardless of `USER`. |
| Kubernetes                      | Yes              | Pair with `securityContext.runAsNonRoot: true` to enforce. |

Running as root is a defensive failure mode we choose not to ship as the default. A consumer that needs root (legacy mount, debugging) can flip `USER app` to `USER root` in their copy of the Dockerfile.

## Listen address (Phase 1000)

Since 0.26.0 a forge server listens on loopback `127.0.0.1` unless the deployment says otherwise, so the Dockerfile sets `SERVER_BIND_ADDRESS=0.0.0.0` to accept traffic from outside the container; `SERVER_PORT` (default 5000) still chooses the port. An image that drops that line is refused at startup: the `server-bind-address` preflight reads `DOTNET_RUNNING_IN_CONTAINER=true` (set by the .NET base images), `KUBERNETES_SERVICE_HOST` or `ReplicaCount > 1` as a deployed posture and will not start a deployed server on the loopback default. A configured `Kestrel__Endpoints__*` or `ASPNETCORE_URLS` takes precedence over `SERVER_BIND_ADDRESS`, as ASP.NET Core documents. An explicitly configured loopback (a sidecar proxy in the same pod) starts with a warning. See [`1000-server-bind-address.md`](../../../docs/migrations/1000-server-bind-address.md).

## Healthcheck

`HEALTHCHECK` in the Dockerfile fires `/usr/local/bin/healthcheck.sh` every 30 seconds (the standard Docker default). The script is a bounded `curl` against the Phase 9k Liveness probe (`/health`) — a 2xx response is healthy, anything else is unhealthy, and `--max-time` caps the total probe duration so a half-open TCP connection does not hang the orchestrator's healthcheck loop.

Two env vars override the defaults:

- `TOOLUP_HEALTHCHECK_URL` — probe URL (default `http://localhost:5000/health`). Override when the orchestrator routes the probe through a sidecar hostname or when the container exposes a non-default port.
- `TOOLUP_HEALTHCHECK_TIMEOUT` — total curl invocation cap in seconds (default `5`).

Liveness vs Readiness: Phase 9k registers both probes at `/health` (Liveness) and `/ready` (Readiness). The Docker `HEALTHCHECK` directive only models one state, so the script targets Liveness; orchestrators that distinguish the two (Kubernetes especially) should configure a separate `readinessProbe` against `/ready`.

## `ProcessProfile` interaction — one image, env-var-driven role

The image runs every `ServerConfig.MultiInstance.ProcessProfile` ([chapter 13](13-deployment-shapes.md), Phase 16a) — set the value at container start:

```bash
docker run -e TOOLUP_PROCESS_PROFILE=AllInOne       myapp:dev
docker run -e TOOLUP_PROCESS_PROFILE=WebOnly        myapp:dev
docker run -e TOOLUP_PROCESS_PROFILE=WorkerOnly     myapp:dev
docker run -e TOOLUP_PROCESS_PROFILE=DispatcherOnly myapp:dev
```

`AllInOne` is the default — both the HTTP pipeline and every background subsystem run. Pure-Kestrel multi-silo deployments scale the web tier and the worker tier independently by running the same image with different profile values:

```text
┌─ web tier (replicas: N) ──┐    ┌─ worker tier (replicas: 1) ─┐
│ TOOLUP_PROCESS_PROFILE=   │    │ TOOLUP_PROCESS_PROFILE=     │
│   WebOnly                 │    │   WorkerOnly                │
│ Kestrel binds :5000       │    │ No HTTP pipeline            │
│ HEALTHCHECK → /health     │    │ HEALTHCHECK → /health       │
│ IJobScheduler skipped     │    │ IJobScheduler runs          │
└───────────────────────────┘    └─────────────────────────────┘
              │                                  │
              └──── shared substrate ────────────┘
        IBlobStorage / IEventStore / Redis INotificationChannel
```

> **WorkerOnly + multi-replica caveat.** Phase 9i (`IDistributedLock`) is unshipped; a `WorkerOnly` (or `DispatcherOnly`) deployment with `ReplicaCount > 1` will duplicate-fire scheduler ticks across replicas. Pin `ReplicaCount = 1` on those silos until Phase 9i lands. Web silos scale freely (`WebOnly` runs no `IHostedService`s — there is nothing to duplicate).

The healthcheck still fires under `WorkerOnly` even though no HTTP pipeline is mounted — Kestrel binds the port, ASP.NET Core's built-in healthcheck endpoint responds, but the SDK's middleware graph is not configured to route module APIs. The script returns 2xx and the orchestrator reports the silo healthy. (A future iteration may switch `WorkerOnly` to `Host.CreateApplicationBuilder()` per the Phase 16a follow-up — the silo would then bind no port at all and the orchestrator's HTTP-shaped healthcheck would need to flip to a process-presence probe.)

## Forwarded-headers trust

Phase 16d (forwarded-headers default-on, shipped 0.4.4) made `ServerConfig.SecurityPosture.TrustForwardedHeaders = true` the SDK default. The Dockerfile does **not** set `TOOLUP_TRUST_FORWARDED_HEADERS=1` — that would be redundant. Reverse-proxy deployments behind nginx / Traefik / Azure App Service ingress / Cloud Run front door / ALB work without any Dockerfile knob.

Set the env var explicitly only to opt **out** (`=0`) for a deployment that intentionally exposes Kestrel directly without a proxy.

**Phase 325 update — auth-requiring modes must scope the trust.** Since Phase 325, `TrustForwardedHeaders = true` with an empty `TrustedProxyCidrs` allowlist is a preflight **Error** on any non-Anonymous (auth-requiring) surface — the deployment refuses to start until you either scope the trust to the terminator's network(s) via `TOOLUP_TRUSTED_PROXY_CIDRS` (e.g. `10.0.0.0/8`) or attest that a single header-stripping proxy fronts every request path via the `TOOLUP_ACCEPT_FORWARDED_HEADERS_FROM_ANY_PROXY=1` escape hatch. The "works with no knob behind any TLS terminator" posture above therefore holds unchanged only for **anonymous-mode** deployments (which keep a Warning, not an Error) or once one of those two knobs is set. See [Phase 325 migration doc](../../../docs/migrations/325-forwarded-headers-cidr-trust.md).

## Per-platform deployment

The same image targets every major container platform. The Dockerfile is portable; only the orchestrator's deployment manifest differs.

### Azure App Service Linux (container mode)

```bash
az webapp create \
    --resource-group <rg> \
    --plan <linux-plan> \
    --name <app-name> \
    --deployment-container-image-name <registry>/<image>:<tag>

az webapp config appsettings set \
    --resource-group <rg> --name <app-name> \
    --settings TOOLUP_PROCESS_PROFILE=AllInOne \
               WEBSITES_PORT=5000
```

`WEBSITES_PORT` tells App Service that the container listens on 5000 (App Service maps the public 443 ingress to that internal port). The platform handles TLS termination + forwarded headers; the SDK's `TrustForwardedHeaders = true` default reads the `X-Forwarded-Proto` / `X-Forwarded-For` chain correctly. On an **auth-requiring** deployment, set `TOOLUP_TRUSTED_PROXY_CIDRS` to the App Service ingress network (or `TOOLUP_ACCEPT_FORWARDED_HEADERS_FROM_ANY_PROXY=1`) per the Phase 325 update above, otherwise preflight refuses to start.

### GCP Cloud Run

```bash
gcloud run deploy <service-name> \
    --image <registry>/<image>:<tag> \
    --port 5000 \
    --set-env-vars TOOLUP_PROCESS_PROFILE=AllInOne \
    --allow-unauthenticated
```

Cloud Run's `--port` flag is the in-container port; the platform exposes the service on 443 + 80. The `--allow-unauthenticated` flag is optional — depending on whether the SDK's `IAuthProvider` handles its own auth or whether Cloud Run's IAM gates ingress.

### AWS ECS Fargate

ECS task definitions describe the container in JSON / YAML; the relevant fragment:

```json
{
  "containerDefinitions": [
    {
      "name": "<app-name>",
      "image": "<registry>/<image>:<tag>",
      "essential": true,
      "portMappings": [
        { "containerPort": 5000, "protocol": "tcp" }
      ],
      "environment": [
        { "name": "TOOLUP_PROCESS_PROFILE", "value": "AllInOne" }
      ],
      "healthCheck": {
        "command": ["CMD", "/usr/local/bin/healthcheck.sh"],
        "interval": 30,
        "timeout": 10,
        "retries": 3,
        "startPeriod": 30
      }
    }
  ]
}
```

The task definition's `healthCheck` block re-states the Dockerfile's `HEALTHCHECK` — ECS prefers the explicit task-definition declaration over the image-level one for managed-rolling-update sequencing.

### Kubernetes (Deployment + Service) — `toolup k8s emit`

This chapter used to carry the Deployment and Service YAML for you to copy and adapt. It no longer
does, because hand-copied YAML drifts from the image spec above the moment either changes. The CLI
emits it from your deploy manifest instead:

```powershell
# A Helm chart: Chart.yaml + values.yaml + templates/
toolup k8s emit --manifest deploy.json --profile WebOnly,WorkerOnly --out ./chart

# Or plain manifests for `kubectl apply -f`
toolup k8s emit --manifest deploy.json --profile AllInOne --format flat --out ./k8s
```

What it emits, and where each value comes from:

| Emitted | Derived from |
|---|---|
| One `Deployment` per `--profile` role | `ProcessProfile` — `TOOLUP_PROCESS_PROFILE` is set per Deployment |
| `replicas` | 2 for `AllInOne` / `WebOnly`; **pinned to 1** for `WorkerOnly` / `DispatcherOnly` (the caveat above) |
| `image`, `containerPort`, `securityContext` | the image spec this chapter documents — port 5000, non-root uid/gid 10001 |
| `livenessProbe` | `runtime.healthcheck.path` (default `/health`), `timeoutSeconds: 10` |
| `readinessProbe` | `/ready`, `timeoutSeconds: 5` — `IHealthCheck.defaultTimeout` |
| probe `initialDelaySeconds` / `periodSeconds` | `runtime.healthcheck.initialDelaySeconds` / `intervalSeconds` |
| env `secretKeyRef` entries | each `secrets[]` entry — **name and key only; the emitter never writes secret material** |
| `Service` | one per HTTP-serving role; worker and dispatcher roles get none |
| `Ingress` hosts + TLS secret names | each `domains[]` entry's `hostname` and `tlsMode` |

Kubernetes is the case where `livenessProbe` and `readinessProbe` separate cleanly: Liveness against
`/health` (restart on failure), Readiness against `/ready` (de-list from Service on failure, do not
restart) — which is why a liveness timeout is given twice the readiness budget. A second
`Deployment` with `replicas: 1` and `TOOLUP_PROCESS_PROFILE=WorkerOnly` shares the substrate via the
same Redis Service + the same persistent-volume-claim-backed `IBlobStorage`; that is exactly what
`--profile WebOnly,WorkerOnly` above emits.

Three things the emitter deliberately does not do: it never writes a `Secret` object (the deploy
manifest carries a secret's name and source, never its value — create the Secret out of band before
installing); it does not consume `app.region`, `modules` or `dependencies`, which are deploy-plane,
composition-root and provisioning facts rather than cluster objects; and it emits ingress hosts
literally rather than as chart values, because a host set is a manifest fact — change the manifest
and re-emit. Run `toolup k8s emit --help` for the full option list.

There is no `dotnet new` template for these files, by decision: the CLI command is the surface. The
`templates/platformsdk-k8s/` directory holds the emitter's embedded sources, not an installable template, so
`dotnet new` lists nothing for Kubernetes.

## Build-context hygiene — `.dockerignore`

The `.dockerignore` ships with sensible defaults that exclude:

- `**/bin/`, `**/obj/` — .NET build artefacts re-created inside the build stage.
- `**/node_modules/` — Node toolchain re-installed inside the build stage if at all.
- `**/output/`, `**/*.fs.js` — Fable transpilation output regenerated by the build stage's Fable target.
- `.git/`, `.gitignore`, `.gitattributes` — VCS state.
- `data/`, `**/data/` — local-filesystem stateful blobs (dev-only `InMemoryEntityStore` / `LocalBlobStorage`).
- `.vs/`, `.vscode/`, `.idea/`, `**/*.user` — editor state.
- `compose.override.yml` family — local-dev orchestration overrides.
- `**/.DS_Store`, `**/Thumbs.db` — OS noise.
- `**/TestResults/`, `**/coverage/` — test-runner output.
- `*.env` (except `*.env.example`) — secrets / dotenvs.

A consumer's repo with even modest node_modules / bin / obj baggage typically pushes the unfiltered build context past 500 MB; the filtered context is usually <50 MB. The cache invalidation surface shrinks proportionally.

## Limitations

- **No streaming-response native support.** The SDK speaks SSE for `IClient.notifications` / AI streaming through standard ASP.NET Core SSE — Docker passes this through transparently because there is no Lambda-style buffered-response intermediary. (Contrast: `ToolUp.Hosts.AwsLambda` buffers the full body before returning to the Lambda runtime; SSE there requires the `RESPONSE_STREAM` Function URL mode covered in that companion's README.)
- **No multi-replica `WorkerOnly`.** Phase 9i unshipped — see the caveat block above.
- **No image-signing pipeline shipped.** The Dockerfile produces an OCI image; signing with cosign / Notary v2 is the consumer's responsibility (and a long-term forge phase — see Wave 11 in the forge roadmap).
- **No SBOM generation step.** The publish stage produces the bits; adding `dotnet sbom-tool` or `syft` to the build stage is a consumer call. The companion does not opine.

## See also

- [`ToolUp.Hosts.Docker` README](../../Hosts/Docker/README.md) — package overview and `dotnet new platformsdk-docker` walkthrough.
- [Chapter 12 — Hosting Models](12-hosting-models.md) — serverless host adapters (Azure Functions / AWS Lambda / GCF) and the hybrid serverless + Kestrel worker silo.
- [Chapter 13 — Deployment Shapes](13-deployment-shapes.md) — pure-Kestrel single-process / web+worker / web+worker+dispatcher partitioning via `ProcessProfile`.
- Phase 16b — the phase that authored this companion.
- [Phase 16d migration doc](../../../docs/migrations/16d-forwarded-headers-default-on.md) — forwarded-headers default-flip rationale.
- [Phase 325 migration doc](../../../docs/migrations/325-forwarded-headers-cidr-trust.md) — CIDR-scoped proxy trust + the auth-mode preflight escalation.
