# The Fact kernel floor moves to 0.2.2

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

From forge 0.44.0 the `Fuaran.Facts` floor is 0.2.2 (Fact wire specification revision 1.3). A metric or subject id
admits ASCII upper case, so a registry that declares camelCase ids (`minOrderValue`, `salesRegion`) builds at
start-up. An id is case-sensitive and never folded. 0.2.2 is binary compatible with 0.2.1, and no fact id, lineage
key or definition digest moved. No public signature of forge changes.

## What a host does

- **A host raising to forge 0.44.0** has nothing to change. If it pinned `Fuaran.Facts` 0.2.2 itself while on
  0.43.x, it drops that pin.
- **A host staying on forge 0.43.x with a camelCase id** pins the kernel itself until it raises forge:

  ```xml
  <PackageVersion Include="Fuaran.Facts" Version="0.2.2" />
  <PackageReference Include="Fuaran.Facts" />
  ```

## What a host can still be refused

The kernel still refuses a display format that carries literal text (a currency sign before `#,##0`): declare the
unit as the currency and the format as `C0` or `C2`. It still refuses the reserved tokens of the specification's
§3.5 when a fact is written. Both, with the full definition-id rule, are in
[the fact-kernel rebase note](1229-fact-kernel-rebase.md#two-refusals-a-host-meets-at-start-up).

## Verify

Start the host. A registry the kernel refuses fails at start-up and names the definition and the rule.
