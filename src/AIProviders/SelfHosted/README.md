# ToolUp.AIProviders.SelfHosted

`IAIProvider` for a chat-completions server the deployment runs itself (vLLM, llama.cpp's `llama-server`,
Ollama and others that speak the OpenAI chat-completions format), for the `ToolUp.AI` companion.

- **No address or model of its own.** `SelfHostedSettings` names the server's root URL and the model, and
  `SelfHostedProvider.create` refuses settings that miss or malform either, naming the setting. Plain `http` is
  admitted only to a loopback or private address, `localhost` or a single-label host name; anything else needs
  `https`.
- **One place to go.** The client follows no redirect and uses no proxy, and goes through the platform egress
  policy on the `AIProvider` surface: a policy admitting only the model's origin is the whole of where a call
  can go.
- **No ability assumed.** Tools, vision, constrained answers and streaming are each off unless the settings
  state them, and the capabilities report exactly what is stated.
- **No text in an error.** A failure carries a status and a fixed description, never the server's reply, the
  partial text of a stream or an exception's message.
- **Closed lists hold.** A structured answer is checked against its schema (`type`, `properties`, `required`,
  `additionalProperties`, `items`, `enum`) before it is returned, and refused without being quoted when it does
  not fit. A schema using any other keyword is refused before anything is sent.
- **Says what answered.** The server must report the model the settings name; another name, or none, is
  refused. The name is the server's own word and proves nothing about its weights.
- **A probe that sends no prompt.** `SelfHostedProviderHealth.create` asks `GET /v1/models` and is healthy when
  the list names the model.

The full guide, with the egress policy that admits only the model's address and what the provider does not
prove, is the `ToolUp.AIProviders.SelfHosted` section of `docs/companions/ai-providers.md`.

Licensed under Apache-2.0.

Part of the ToolUp Platform SDK — see [github.com/ToolUp-Forge/toolup-forge](https://github.com/ToolUp-Forge/toolup-forge) for full documentation.
