# Migration — Phase 1742: a provider for a model the deployment hosts itself

> **Valid as of SDK 0.54.0, the release `ToolUp.AIProviders.SelfHosted` first ships in.** This page records the
> release it shipped in; it is not rewritten as the API moves.

**Status:** additive. A new package; no other package's surface moves, and a host that does not reference it behaves
as before.

**Affected:** a deployment that runs its own chat-completions server (vLLM, llama.cpp's `llama-server`, Ollama and
others that speak the OpenAI chat-completions format) and wants the AI tier to call that server and no other.

## What changes

- **A new package, `ToolUp.AIProviders.SelfHosted`,** in the ai-providers group. It implements `IAIProvider` for a
  server the deployment runs. It holds no address and no model of its own.
- **The settings name where and what.** `SelfHostedSettings` carries `Address` (the server's root URL), `Model` (the
  name the server reports), `KeySecret` (optional: the secret-store key holding a bearer token, named and never valued)
  and `Abilities` (`Tools`, `Vision`, `ConstrainedAnswers`, `Streaming`, each off unless stated).
  `SelfHostedSettings.create` and `.validate` refuse a missing or malformed address or model, and
  `SelfHostedSettingError.describe` names the setting.
- **Which addresses are admitted.** `https` to any address. Plain `http` only to a loopback or private
  address, `localhost` or a single-label host name.
- **One place to go.** The client follows no redirect and uses no proxy, and goes through the platform egress policy
  on the `AIProvider` surface.
- **No text in an error.** A failure carries a status and a fixed description, never the server's reply, the partial
  text of a stream or an exception's message.
- **A structured answer is checked before it is returned** against its schema (`type`, `properties`, `required`,
  `additionalProperties`, `items`, `enum`). A schema using any other keyword is refused before anything is sent.
- **The served model must be the one named.** Another name, or none, is refused. A per-call request for a different
  model is served on the configured model and reported as a fallback.
- **A health probe that sends no prompt.** `SelfHostedProviderHealth.create` asks `GET /v1/models` and is healthy when
  the list names the model.

## What to do

Nothing, unless you host a model. To use one:

1. Reference `ToolUp.AIProviders.SelfHosted`.
2. Build the settings with `SelfHostedSettings.create`, and the provider with
   `SelfHostedProvider.create secretStore settings`.
3. Compose it as the only provider with `DefaultAIProviderFactory.singleProvider`, and register
   `SelfHostedProviderHealth.create` beside the host's other health checks.
4. Set the egress policy for the `AIProvider` surface to admit the model's origin and nothing else. That policy is the
   whole of where a call can go.
5. State each ability the server really has. The provider's capabilities report exactly what the settings state.

The full guide is the `ToolUp.AIProviders.SelfHosted` section of `docs/companions/ai-providers.md`.

## Not covered

- The model's name is the server's own word. Nothing here proves which weights the server has loaded.
- The key secret is read on each call, not at start: a missing key fails each call and the health probe, and the host
  still starts.
- The other AI providers are unchanged by this phase.
