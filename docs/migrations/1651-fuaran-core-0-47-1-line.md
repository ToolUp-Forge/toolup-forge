# Forge moves to the Fuaran.Core 0.48.0 line

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

Forge's Fuaran pins move together, so every restore graph holds one `Fuaran.Core` (0.48.0) and one
`Fuaran.Compute` (0.53.0):

| Pin | Was | Now |
|---|---|---|
| `Fuaran.Core.*` | 0.46.0 | 0.48.0 |
| `Fuaran.Compute.*` | 0.50.1 | 0.53.0 |
| `Fuaran.UI` and its tier | 0.113.1 | 0.120.0 |
| `Fuaran.DB` | 0.7.0 | 0.10.0 |
| `Fuaran.Facts` | 0.4.1 | 0.5.0 |
| `Fuaran.MethodCards` | 0.1.0 | 0.3.0 |
| `Fuaran.MVU`, `Fuaran.MVU.React` | 0.2.0 | 0.5.0 |

A consumer that pins any of these itself raises it to the same version; one that takes them through
forge's packages changes nothing in its project file.

## What a consumer changes

**An aggregate names its weight.** `Fuaran.Compute.Agg` gains `Weight: string option`, read only by
the weighted aggregates. A record literal adds `Weight = None`; nothing else moves.

**A match over a column, a cell or a column type covers the 64-bit integer.** `Fuaran.Core.Column`
gains `ColumnType.Int64Type`, `Cell.Int64` (an `int64`) and the `ColumnData.Int64s` vector. A match
that names every case stops compiling until it names the new one. A match with a default arm still
compiles and takes it silently, so search for those. Read the value as the `int64` it is, or as a
`decimal`; a `float` does not hold every one. Forge's own reads carry it exactly:

- a view's or a slice's series draws it, and `evaluate_pipeline` can assert a column of it;
- a pipeline block shows its digits, and a page's grid aligns it as a number;
- a method profile counts it as numeric;
- a scored frame returns it as `DatasetValue.Int`.

A `Fuaran.UI` document does not carry one: a tree that embeds an `int64` column, cast or cell is
refused when it is decoded. Put the column in as `decimal`, which holds every digit, as forge's layout
preview does. Data a host hands the renderer itself may hold one, and draws as its digits.

A dataset's own `Int` column still enters a Compute fit as 32-bit integers: a value outside them is
refused, naming its column.

**A match over a `Fuaran.DB` refusal covers `ExpressionTooLarge`.** `PipelineRefusal`,
`PolicyRefusal` and `TemplateRegistrationError` each gain the case: an expression past the bounds the
check walks is refused whole.

**Styling lives on the node, not on the spec.** `Fuaran.UI` retires the per-spec styling fields onto
`Node.Style`:

| Was | Now |
|---|---|
| `Fuaran.button id { … Variant = ButtonVariant.Primary }` | `Fuaran.primaryButton id { … }` (likewise `secondaryButton`, `tertiaryButton`, `destructiveButton`) |
| `Fuaran.badge id { Label = l; Variant = BadgeVariant.Success }` | `Fuaran.badge id { Label = l } \|> Node.withTone ToneVariant.Success` (`Neutral` is `Subdued`) |
| `Fuaran.callout id { … Tone = t }` (also toast, progress, icon, fact, metric) | `Fuaran.callout id { … } \|> Node.withTone t` |
| `Role = BoxRole.Card` | `Role = BoxRole.Section`, then `\|> Node.withSurface SurfaceRole.Region \|> Node.withAppearance Appearance.Outline` |
| a tree op setting a spec's `Tone` | `TreeOp.PatchStyle(id, { StyleDelta.empty with Tone = Some t })` |

A `BoxRole.Section` box honours its `Layout`, which a `Card` box ignored.

**Text measurement moves down a package.** `Fuaran.UI.Charts.TextMetrics` is now
`Fuaran.UI.TextMetrics`, in `Fuaran.UI` itself, with the same members. Code that measures a label
changes the name it opens.

**The node toolkit follows.** `Nodes.Actions.button` takes the Fuaran button builder where it took a
`ButtonVariant`: `Nodes.Actions.button id Fuaran.secondaryButton label disabled msg`.
`Nodes.badge id tone label` and `Nodes.Panel.asCard` (the card surface on any node) are new;
`Nodes.Panel.card` draws a section box with that surface.

**A hand-performed effect names its reply.** Under `Fuaran.MVU` 0.3.0 and later a performer hands a
message over with its message kind, and the runtime refuses a kind the effect kind's `Replies` does
not declare. Forge's performer names every reply and subscription event `RemoteEffect.ReplyKind`,
which each of its answering kinds declares, so a module that returns steps changes nothing. Code that
performs a `RemoteEffect` by hand passes a two-argument callback:

```fsharp skip=fragment
match RemoteEffect.perform effect with
| Performance.Signal fire -> fire ()
| Reply answer -> answer (fun _kind msg -> dispatch msg)
```

A consumer with an interpreter of its own reads `Fuaran.MVU`'s release notes for 0.3.0 and 0.4.0 (0.5.0 raises its floors only):
`Handled.Perform` is handed a `Placement`, `Started.Start` a `Deliver<'msg>`, `Fuel` gains `Parked`
and `Refusals`, `DrainBuffer.Push` returns `bool`, and `HarnessOptions` gains `ReplyKind`.
