# XenoAtom.Qmp

Protocol-only asynchronous QMP client for .NET 11. It does not start QEMU or
implement Melody guest operations. The library enables NativeAOT/trimming
analysis and uses source-generated JSON metadata.

```csharp
await using var qmp = await QmpClient.ConnectTcpAsync("127.0.0.1", 4444);
QmpVmStatus status = await qmp.QueryStatusAsync();
```

## Transport contract

- The greeting and `qmp_capabilities` negotiation share a handshake timeout.
- JSON messages are newline-delimited. `MaxMessageBytes` excludes the LF or
  CRLF delimiter. EOF with any unterminated bytes is a protocol error.
- Commands may execute concurrently; responses must echo their command IDs.
  Timeout/cancellation after a completed write removes the pending command.
  An interrupted write disconnects the client because it may have sent a partial
  frame.
- `ReadEventsAsync` uses a bounded, non-blocking queue. Multiple readers compete
  for events; this is not a broadcast stream. Queue overflow uses the configured
  drop policy. `EventReceived` is separate and runs on the protocol reader:
  subscribers must not block, synchronously wait for commands, or wait for
  disposal. One throwing subscriber does not prevent other subscribers running.
- Dispose the client to release its transport. With `leaveOpen`, the caller owns
  the stream; custom streams must honor cancellation to support prompt teardown.

## Images and input

`QmpKeyMapper` maps US QWERTY printable ASCII and common control-key aliases.
Absolute pointer scaling clamps coordinates, including one-pixel displays.

`PpmToPngConverter` supports P6 comments, 8/16-bit samples, and maxval scaling.
It preserves the single raster delimiter, rejects samples above maxval, and
bounds dimensions, pixel count and stream input. Headers are limited to 64 KiB.
PNG validation checks chunk framing, CRCs, IHDR fields and required IDAT/IEND
chunks; it does not decompress or validate raster samples.

## Verification

From the repository root:

```sh
dotnet build src/XenoAtom.Qmp.Tests/XenoAtom.Qmp.Tests.csproj -c Release
dotnet test src/XenoAtom.Qmp.Tests/XenoAtom.Qmp.Tests.csproj -c Release
```

Live tests require `qemu-system-x86_64` on PATH or in its standard Windows
installation directory. They report inconclusive when it is unavailable.

The separate `src/XenoAtom.Qmp.Tests/AotSmoke` executable roots the entire library
for trimming analysis and exercises the client with JSON reflection disabled.
Publish it with `dotnet publish -c Release -r <RID>` from that directory, then run
the resulting native executable. This requires the platform's NativeAOT toolchain.
