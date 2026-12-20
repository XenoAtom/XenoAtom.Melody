# Melody Stage 2 / Track 3A

`MelodySystemHost` owns the broker, input, display, readiness endpoint and optional
development-channel server. `RunAsync` is a single-use lifecycle. `Initialize`
and `StepOnce` support deterministic host tests; `DisposeAsync` (or `Dispose`)
cancels and joins all work before releasing shared resources.

## Lifecycle contract

- Readiness is exactly `MELODY_READY:<generationId>\n`, after broker setup,
  display/console fallback, input initialization and the first rendered frame.
  Failed readiness is a startup failure, not a successful signal. The inherited
  pipe stays owned until teardown.
- Self-test and demo requests coalesce while active. The original request's
  cancellation token and host lifetime cancel that work; cancellation propagates.
- Teardown joins development handlers and verification workers, stops/reaps
  children (including descendants), revokes leases, releases client surfaces and
  input/uevent FDs, then disposes renderer/swapchain, readiness and final logging.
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
using `LinuxConfinedBuildProcessRunner`. This provides Landlock v6, seccomp,
network isolation, cgroups, bounded capture and stop/reap cleanup, without an
unconfined `Process.Start` fallback. Its UID/GID defaults to 65533, distinct from
the demo's 65534. Explicit process-runner injection is a trusted host-test seam.
Restore/build disable ambient directory imports, use an explicit local NuGet
configuration, and never invoke a shell. Temporary directories are created under
a supervisor-owned root without following links.

The demo's startup socket is a launch-bound bearer capability, not authenticated
by the socketpair creator's `SO_PEERCRED`. Its binary protocol checks exact message
types, correlation IDs, flags, lengths and FD counts. The compositor accepts only
immutable, non-executable sealed memfd backing for this protocol, verified before
ownership transfer with `Detach`. The sandbox diagnostic probes the known-existing
root directory; missing files and non-Linux simulation do not count as a denial.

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

**Bootstrap integration gap:** the current Bootstrap supervision loop treats
Stage 2 exit 75 as an unexpected crash. The default rebuild handler only queues
that exit request; it does not itself run a build. Supervisor dispatch for that
code is required before claiming end-to-end rebuild/activation. These directories
do not implement or modify Bootstrap.

**Dashboard integration gap:** System advertises a SELF-TEST click target, but the
shared Graphics canvas only draws PING, CYCLE THEME and REBUILD. A visible
self-test button needs a shared Graphics layout/rendering change; F5 already
triggers the self-test. The current click test does not qualify button visibility.
