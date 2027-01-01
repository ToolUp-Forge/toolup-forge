# Migration — Phase 1236: the layout tools take a block the model composed, under a language profile

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Facts.Presentation.Server 0.57.0. Additive and opt-in: a deployment that does not call the new
verb has the same tool schemas, byte for byte, refuses a composed block as it did, and edits and previews its pages as
it did.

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
- **Only the composed block is held to the profile.** A block built from a request, and every other edit, is not.
  `layout_set_section` takes no composed block: add a section, then compose into it.

## What changes for the metrics and sparklines a page already has

Only in a deployment that calls `withLayoutLanguageProfile`, and then for every `Metric` and `Sparkline` of its pages,
seeded ones included, since a stored page does not say which nodes were composed:

- **They follow their request.** `layout_set_request` and `layout_set_default` rebind one that draws the changed
  request, as they do a chart or grid. Known limit: when `layout_set_default` changes several requests that one metric
  names, only the last of them is followed; change those with `layout_set_request`.
- **Their requests stay with the page.** A request only a metric's `trend` or `comparisons` names is kept, where an edit
  used to drop it.
- **An edit can be refused that was accepted.** A kept request joins the read-set check. Where it names a table, metric
  or subject level the deployment does not declare, every edit of that page but a reset is refused (`undeclared`).
  Declare it, or take the trend or comparison out of the page, before adopting the profile.
- **The preview shows them.** A `Metric` is drawn when each request it names resolves to one numeric column and one row,
  a `Sparkline` when its request resolves to one numeric column. Any other is replaced by a "Not shown" note in every
  proposal's preview of its page; the stored node is unchanged.

## Verification

`dotnet src/ToolUp.Platform.Tests/bin/Debug/net10.0/ToolUp.Platform.Tests.dll --filter "ToolUp.Platform.Tests.Layout tools"`.
In a running deployment, `layout_add_block`'s schema lists `composed` and names the profile.

## Rollback

Remove the `withLayoutLanguageProfile` call. Blocks already saved stay on their pages and keep drawing their requests. A
saved metric or sparkline no longer follows: changing its request leaves it naming one the page does not hold, and the
next edit drops a request only a trend or comparison names.
