# XenoAtom.Qmp.McpServer

Stdio MCP server for QEMU lifecycle, screenshots, input, serial output and the
Melody guest channel. CLI output and host/QEMU logging go to stderr; stdout is
reserved for MCP JSON-RPC messages.

```sh
dotnet run --project src/XenoAtom.Qmp.McpServer -- --qmp 127.0.0.1:4444
```

Use `--help` for startup configuration. VM launch uses typed profiles and an
argument vector, not caller-provided shell commands. Control endpoints for managed
QEMU instances bind to loopback. QEMU and configured external endpoints must be
trusted; loopback alone does not authenticate another local process.

## Lifecycle and screenshots

Operations are serialized against start, stop, replacement and disposal.
Disposal cancels active transport operations before waiting for teardown.
Both child-process output pipes are drained in bounded chunks.

Each session creates a private screenshot directory. `--screenshot-dir` selects
its **parent**, not a shared output directory. Generated screenshots are removed
after each request and the owned child directory is removed on disposal; existing
parent contents are preserved. Native PNG is validated before use, with a PPM
fallback for unsupported or invalid PNG output.

Screenshot parents and workspace roots must not traverse symlinks or reparse
points. Keep their permissions private to the runner and trusted QEMU process.
The runner is not a sandbox against processes running with the same user identity.

## Guest channel and source sync

- `guest_inspect` and `guest_logs` are available without development privileges.
- `guest_sync` and `guest_rebuild` require `--enable-dev-channel`.
- Sync reads 1–4096 workspace-relative files, bounded by `--max-sync-bytes`
  (8 MiB by default). It rejects traversal, alternate data streams, reserved
  filenames, symlinks, junctions and linked roots/ancestors.
- Reads verify the actual opened handle's path before reading file contents,
  rather than relying solely on validation before open. These secure file reads
  currently support Windows and Linux (Linux requires `/proc/self/fd`).
- Wire frames have a four-byte little-endian length and a 16 MiB default bound.
  Invalid framing, unexpected IDs/versions and cancellation during I/O make the
  channel unusable; reconnect before the next request.
- Sync verifies the manifest, every unique file acknowledgment, sizes and totals.
  SHA-256 checks provide transfer consistency, not peer authentication.

## Serial console

Console cursors count bytes and remain monotonic across `Clear()`. Reads report
evicted/skipped bytes explicitly. An initial partial UTF-8 character is skipped;
an incomplete trailing character is retained until more bytes arrive. Use a
`maxBytes` of at least four to make progress across any complete UTF-8 character.
Custom attached streams must honor cancellation, especially with `leaveOpen`.

## Verification

```sh
dotnet build src/XenoAtom.Qmp.McpServer.Tests/XenoAtom.Qmp.McpServer.Tests.csproj -c Release
dotnet test src/XenoAtom.Qmp.McpServer.Tests/XenoAtom.Qmp.McpServer.Tests.csproj -c Release
```

Tests cover real MCP stdio initialization/tool discovery, CLI stdout isolation,
mock transports, path containment, serial decoding and installed-QEMU lifecycle
smoke tests. Live tests report inconclusive if QEMU is unavailable.
