# Melody Stage 2 / Track 3A

`MelodySystemHost` owns the broker, input, display and optional
development-channel server. `RunAsync` is a single-use lifecycle. `Initialize`
and `StepOnce` support deterministic host tests; `DisposeAsync` (or `Dispose`)
cancels and joins all work before releasing shared resources.

## Lifecycle contract

- The host is ready after broker setup, display/console fallback, input
  initialization and the first rendered frame. `Program` then tells `SystemServices`,
  which says [`ready` to PID 1](../../doc/01-design/02-boot-and-self-hosting.md#link-between-pid-1-and-stage-2)
  when the required services work too.
- `RequestShutdown` takes the reason (`SystemEnd`), and the first one counts.
  `RunAsync` returns it. The services end after the host, and the last message to
  PID 1 says what happens next.
- Self-test and demo requests coalesce while active. The original request's
  cancellation token and host lifetime cancel that work; cancellation propagates.
  With `ShowDemoApp`, the demo keeps submitting frames after its verification, so
  its request stays active until the app stops.
- Teardown joins development handlers and verification workers, stops/reaps
  children (including descendants), revokes leases, releases client surfaces and
  input/uevent FDs, then disposes renderer/swapchain and final logging.
- Virtio-serial is opened only when the boot configuration enables
  `melody.dev_channel=1`. Bootstrap's environment override accepts only `1`.
  An explicitly injected test stream may serve inspection when disabled, but
  `guest_sync` and `guest_rebuild` remain denied by `GuestDevChannelHost`.
  The Linux device uses nonblocking, cancellation-aware reads/writes so an idle
  virtio read cannot hold host teardown indefinitely.
- Rebuild shutdown occurs only after the successful response body and flush.
  A slow, failed or replaced error response cannot trigger the old timed exit.

## Confinement and IPC

Missing policy uses the built-in least-privilege catalog. Malformed, unreadable,
linked or generation-mismatched policy denies all components. Policy is bound to
the running generation; it is not silently rebound.

The production SDK self-test authorizes its private work root and quota before
using `LinuxConfinedBuildProcessRunner`. This provides a mount namespace with only
the granted files, Landlock, seccomp, network isolation, cgroups, bounded capture and stop/reap cleanup, without an
unconfined `Process.Start` fallback. Its UID/GID defaults to 65533, distinct from
the demo's 65534. Explicit process-runner injection is a trusted host-test seam.
Restore/build disable ambient directory imports, use an explicit local NuGet
configuration, and never invoke a shell. Temporary directories are created under
a supervisor-owned root without following links.

The demo's startup socket is a launch-bound bearer capability, not authenticated
by the socketpair creator's `SO_PEERCRED`. Its binary protocol checks exact message
types, correlation IDs, flags, lengths and FD counts. The compositor accepts only
immutable, non-executable sealed memfd backing for this protocol, verified before
ownership transfer with `Detach`. The demo checks
[each layer of its sandbox](../../doc/01-design/04-capabilities-and-security.md#component-file-view)
before its first message, and the launcher logs the mounts and the root directory of
its process. Only the probe socket is mounted from `/run`. The launcher closes the
listener and removes its host pathname before the live session.

`LogLandlockDenials` enables [best-effort tracing](../../doc/01-design/04-capabilities-and-security.md).
Missing tracepoints produce a warning, not a change to confinement.

## Verification and integration limits

Build each of System, DemoApp and System.Tests with `-c Release -warnaserror`, then
run `dotnet test src/XenoAtom.Melody.System.Tests/XenoAtom.Melody.System.Tests.csproj -c Release --no-build`
from the repository root. Tests include headless rendering, MCP client wire
round-trips, blocked/failed response flushes, policy and cancellation regressions,
and tracked-descriptor cleanup. Linux-only tests exercise actual memfd/SCM_RIGHTS
and descriptor-relative directory setup; Windows skips those tests.

Headless tests do not qualify Linux DRM/CRTC restoration, VT handoff, virtio-serial
driver cancellation or full kernel confinement in a booted guest. Those still
require VM acceptance.

**Self-host rebuild gating:** `guest_rebuild` and the dashboard REBUILD button
require `BootConfig.CanSelfHostRebuild` (`melody.mode=selfhost` without
`melody.prebuilt=1`) unless a custom `RebuildExecutor` is injected. On standard
and dev prebuilt images, rebuild requests are rejected cleanly with an explicit
error. When `CanSelfHostRebuild` is active, `SystemCompiler` runs the isolated
rebuild while Stage 2 works, and Stage 2 then ends with `restart <generation>`.
It also compares the sources with its own generation when it starts.
