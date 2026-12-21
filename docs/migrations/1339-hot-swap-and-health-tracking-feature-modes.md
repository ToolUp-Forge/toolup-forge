# Phase 1339 - hot swap and health-state tracking are feature modes (consumer migration)

> **Valid as of the 0.55.0 draft.** Breaking for a consumer that names either type or field below; a
> deployment that sets neither is unchanged.

**What changes.** Two on/off switches that sat outside the `FeatureMode` convention now use it.

1. **`HotSwapMode` is removed.** `CompositionHotSwap.swap` takes a `FeatureMode` as its first argument, and
   `ServerConfig` gains `CompositionHotSwap: FeatureMode`, default `FeatureMode.Disabled`, bound from the new
   key `TOOLUP_COMPOSITION_HOT_SWAP` (`enabled`/`on`/`yes`, `disabled`/`no`/`off`). The refusal text now names
   `ServerConfig.CompositionHotSwap`.
2. **`Observability.HealthStateTracking` is a `FeatureMode`, not a `bool`.** The default stays off. The key
   `TOOLUP_HEALTH_STATE_TRACKING` still takes the boolean tokens (`true`/`false`/`1`/`0`), so an existing
   environment binds exactly as before.

**What you edit.**

| Before | After |
|---|---|
| `CompositionHotSwap.swap HotSwapMode.EnabledHotSwap ...` / `NoHotSwap` | `CompositionHotSwap.swap FeatureMode.Enabled ...` / `FeatureMode.Disabled` (or pass `config.CompositionHotSwap`) |
| `{ cfg.Observability with HealthStateTracking = true }` | `{ cfg.Observability with HealthStateTracking = FeatureMode.Enabled }` |
| `if cfg.Observability.HealthStateTracking then` | `if cfg.Observability.HealthStateTracking = FeatureMode.Enabled then` |

A full-literal `ServerConfig` construction also needs `CompositionHotSwap = FeatureMode.Disabled`.

**Unchanged.** The composition manifest's sealed config knobs are untouched, so no existing binding drifts.
