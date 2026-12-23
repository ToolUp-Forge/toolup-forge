# Release notes

One file per change that rides or advances the core `<Version>` declared in `Directory.Build.props`. A change adds
its own file and edits nobody else's, so two changes never meet here.

**Name:** `<phase>.md`, for example `1234.md`. A second note for the same phase is `<phase>-<slug>.md`; a change with
no phase number is `<slug>.md`.

**Content:** exactly one line.

    - <phase> (<version it rides>): <class> — <one sentence>

- `<phase>` is the phase number, or the slug where there is none.
- `<version it rides>` is that `<Version>`, or `next release`.
- `<class>` is what the surface guard says the change is: `breaking`, `additive` or `none`. A short qualifier may
  follow it in parentheses.
- The sentence names what a consumer must know, with its migration note under `docs/migrations/` if there is one.

The Build test pack refuses any other file here except this one.

**What happens to a note.** `dotnet run --project Build.fsproj -- Changelog --draft` prints the next release's section
with every note in this folder. At the release, `-- Changelog` writes the notes the tag carries into that release's
section of `CHANGELOG.md` and removes their files; both go to `main` in the release's follow-up commit
([release process](../docs/platform/release-process.md#the-changelog-is-rendered-at-release)).

**Order.** A section lists its notes by the number their file name starts with, then by name; a name with no number
comes last. It is not the order they landed in: that order is lost in a shallow clone, tied within one merge and
undefined for a note that is not committed yet, and the section must render the same everywhere.

An unwanted note is a file to delete, and a wrong one a file to edit, until the release that carries it is tagged.
