# ToolUp.Media.FFmpeg

Local-ffmpeg transcode sub-companion for
[`ToolUp.MediaLibrary`](../MediaLibrary/README.md): executes
the media library's poster-frame and HLS-rendition transcode hooks
against an operator-provided `ffmpeg` binary. Opt-in — deployments
without transcode needs (or that use the cloud sub-companion) never
reference it.

An upload is treated as hostile input. Every `ffmpeg` / `ffprobe` run
has a deadline (its process tree is killed at expiry), drains both pipes
concurrently, reads no console input, opens only the local file it was
handed (`-protocol_whitelist file,crypto`) with the demuxer the declared
media type names, and works in an owner-only temp directory removed on
every exit path. A media type outside the companion's list is refused
before any process starts. Derivations share a bounded number of slots;
`FFmpegLimits` sets the deadline and the bound, and `createWithLimits` /
`createTranscoderWithLimits` take one instance between them.

See
[`docs/companions/media-library.md`](https://github.com/ToolUp-Forge/toolup-forge/blob/main/docs/companions/media-library.md).
