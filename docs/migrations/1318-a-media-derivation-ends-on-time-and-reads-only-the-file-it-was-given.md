# Phase 1318 — a media derivation ends on time and reads only the file it was given

> **Valid as of SDK 0.48.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Media.FFmpeg, the next release of its version group. Additive on the public surface: no member
is removed, renamed or retyped, no record gains a field and no union gains a case.

**Affected:** a deployment that composes `FFmpegMediaProvider.create` or `FFmpegMediaProvider.createTranscoder`.
Nothing to change at the call site; three behaviours change, all toward refusing hostile input.

## What changes

- **Every `ffmpeg` / `ffprobe` run has a deadline.** Both pipes are drained concurrently, so a file that makes the
  binary write a flood of diagnostics no longer deadlocks it; a run still going at the deadline has its whole process
  tree killed, and the derivation answers `Error` with the typed failure's one rendering,
  `FFmpegRunFailure.describe (FFmpegRunFailure.TimedOut …)`. The default deadline is ten minutes per run.
- **Derivations are bounded per deployment.** A probe, a poster extraction or an HLS pass waits for one of a fixed
  number of slots (half the processors, at least one). `create` and `createTranscoder` share one bound,
  `FFmpegLimits.Default`, so a process that composes both is bounded once.
- **A run reads only the file it was handed, with the demuxer the media type names.** Every run passes `-nostdin`
  (`ffmpeg`), an error-only or quiet log level, `-protocol_whitelist file,crypto` and `-f <demuxer>` taken from the
  declared MIME type. The accepted types are `video/mp4`, `video/quicktime`, `audio/mp4` (read as MP4),
  `video/webm`, `audio/webm` (Matroska), `video/ogg`, `audio/ogg`, `audio/mpeg` and `audio/wav`. **Any other type is
  refused before a process starts**: `ExtractPoster` and the HLS passes answer `Error`, and `Probe` answers an empty
  probe. Before this phase such a type was sniffed from its bytes, which is how a playlist uploaded as video could
  name other inputs. `application/x-mpegURL`, which the media library's default options accept for upload, is no
  longer derived by this companion.
- **The working files are owner-only.** Each derivation works in a fresh temp directory only the current user can
  open (an explicit owner-only ACL on Windows, mode 0700 elsewhere), removed on every exit path; the HLS key file is
  written owner-only (0600) and deleted first, a failed or timed-out run included.

## What to change

Nothing, unless the defaults do not fit. To set the deadline or the bound, build one `FFmpegLimits` and hand the
SAME instance to both providers, so they share it:

```text
let limits = FFmpegLimits(TimeSpan.FromMinutes 20.0, 2)
options
|> MediaLibraryCompanionOptions.withDerivation (FFmpegMediaProvider.createWithLimits limits None None)
|> MediaLibraryCompanionOptions.withTranscoder (FFmpegMediaProvider.createTranscoderWithLimits limits None)
```

A deployment that relied on deriving a media type outside the list above maps the upload to a listed type, or
leaves that type underived.

New surface: `FFmpegLimits` (`RunTimeout`, `MaxConcurrentDerivations`, `Default`), `FFmpegRunFailure`
(`LaunchFailed`, `Exited`, `TimedOut`) with `FFmpegRunFailure.describe`, `FFmpegMediaProvider.createWithLimits` and
`FFmpegMediaProvider.createTranscoderWithLimits`.
