# Forge moves to the Fuaran.Core 0.47.1 line

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

## What changes

Forge's Fuaran pins move together, so every restore graph holds one `Fuaran.Core` (0.47.1) and one
`Fuaran.Compute` (0.52.0):

| Pin | Was | Now |
|---|---|---|
| `Fuaran.Core.*` | 0.46.0 | 0.47.1 |
| `Fuaran.Compute.*` | 0.50.1 | 0.52.0 |
| `Fuaran.UI` and its tier | 0.113.1 | 0.119.0 |
| `Fuaran.DB` | 0.7.0 | 0.9.0 |
| `Fuaran.Facts` | 0.4.1 | 0.4.2 |
| `Fuaran.MethodCards` | 0.1.0 | 0.2.0 |
| `Fuaran.MVU`, `Fuaran.MVU.React` | 0.2.0 | 0.4.0 |

A consumer that pins any of these itself raises it to the same version; one that takes them through
forge's packages changes nothing in its project file.

## What a consumer changes

**An aggregate names its weight.** `Fuaran.Compute.Agg` gains `Weight: string option`, read only by
the weighted aggregates. A record literal adds `Weight = None`; nothing else moves.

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

A consumer with an interpreter of its own reads `Fuaran.MVU`'s release notes for 0.3.0 and 0.4.0:
`Handled.Perform` is handed a `Placement`, `Started.Start` a `Deliver<'msg>`, `Fuel` gains `Parked`
and `Refusals`, `DrainBuffer.Push` returns `bool`, and `HarnessOptions` gains `ReplyKind`.
