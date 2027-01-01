# Migration — Phase 1236: the layout tools take a block the model composed, under a language profile

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Presentation.Server 0.57.0. Additive and opt-in: a deployment that does not call the new
verb has the same tool schemas, byte for byte, and refuses a composed block as it did.

**Affected:** a deployment that composes the layout tools ([1167](1167-layout-tools.md)) and registers a language
profile for its assistant ([1138](1138-a-language-profile-for-the-assistant.md)). Until now the profile shaped the
prompt only: no tool let the model place a block it had composed.

## What to do

Pass the registered profile to the layout tools. It is the value the system prompt's fragment is made from, so it is
registered once and given to both:

```diff
  (app, AIOptions.create factory providerProfile)
  |> PresentationCompose.withLayoutTools
+ |> PresentationCompose.withLayoutLanguageProfile profile
```

Keep `PromptFragment.ofLanguageProfile profile` in the system prompt. The tool's schema names the kinds; the fragment
also lists the fields of each. `withLayoutLanguageProfile` composes the layout tools when they are not composed, and may
come before or after `withComparisonOffsets`.

## What the model may now compose

`layout_add_block` takes `composed`, one Fuaran-UI node, in place of `request`, with the same `into`, `before` and
`after`. With a profile that admits `Box`, `Markdown` and `Chart`, this adds a card beside the revenue chart:

```json
{
  "module": "trade", "page": "daily", "after": "revenue",
  "composed": {
    "id": "summary",
    "kind": {
      "$type": "Box", "role": "Group", "layout": { "$type": "Auto" }, "heading": "Summary",
      "children": [
        { "id": "summary-note", "kind": { "$type": "Markdown", "text": "Revenue by site." } },
        { "id": "summary-chart", "kind": { "$type": "Chart", "kind": "Bar", "xField": "subject", "yFields": ["revenue"],
            "source": { "$type": "Query", "name": "revenue-by-site" } } }
      ]
    }
  }
}
```

- **The profile is the grammar.** A kind, field or node property it does not admit is refused, naming the node.
- **Rows come from a request the page holds.** Every chart, grid, metric and sparkline names a presentation request of
  the page by its full key. A metric's `trend` and `comparisons` are held to the same rule as its `value`. To draw a new
  request, add it with `request` and save it first.
- **Words are the model's.** Admit `Markdown`, `Fact` or `LabelValueRow` knowing that the grammar checks their shape and
  not the figures in them.
- **Only the composed block is judged.** A block built from a request, and every other edit, is checked as before.
  `layout_set_section` takes no composed block: add a section, then compose into it.

## Two fixes every deployment gets

- `layout_set_request` and `layout_set_default` now rebind a `Metric` or `Sparkline` that draws the changed request, as
  they did a chart or grid. It was left naming a key the page no longer held. A request only a metric's `trend` or
  `comparisons` names now stays with the page.
- The preview draws a `Metric` whose request holds one figure and a `Sparkline` whose request holds one series, and shows
  a note in place of any other.

## Verification

`dotnet src/ToolUp.Platform.Tests/bin/Debug/net10.0/ToolUp.Platform.Tests.dll --filter "ToolUp.Platform.Tests.Layout tools"`.
In a running deployment, `layout_add_block`'s schema lists `composed` and names the profile.

## Rollback

Remove the `withLayoutLanguageProfile` call. Blocks already saved stay on their pages and keep drawing their requests.
