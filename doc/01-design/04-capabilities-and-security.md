# 04 — Capabilities, Security & IPC

Melody uses **capability-oriented policy over Linux**, not a claim that Linux becomes a pure object-capability kernel. Bootstrap, the initial System host, native drivers and the runtime are trusted. Apps and source-build workers are confined even if they invoke raw native/BCL APIs.

## Broker Authority and Routing

- **Policy grants; manifests request.** A component cannot authorize itself by naming a device, filesystem path, or another component ID. Supervisor-owned policy resolves named resources against an immutable generation.
- **Bind endpoints to launches.** The broker creates the startup channel and records the instance, rights, generation and supervised process. Client-supplied IDs, PID integers, and FD numbers are not authentication.
- **Credentials have scope.** `SO_PEERCRED` on a socketpair reflects its creators, not whichever child later inherits it. Where sender identity matters, validate kernel-supplied per-message credentials against the launch record and namespace/UID policy. A transferable endpoint is otherwise a bearer capability.[^unix]
- **Route only authorized operations.** Services receive a pre-authorized endpoint or broker-validated request; never resolve a client's arbitrary path using the broker's unrestricted credentials.
- **Attenuate explicitly.** Derived rights are an intersection of the caller's grant and policy. Reduced directory access uses a confined subtree/open operation; “read-only” metadata on a writable FD has no kernel effect.
- **Revocation is limited.** Brokered handles have generation/lease state checked on every operation. Closing a broker copy does not revoke a recipient's duplicated FD, mapping, or queued I/O. Strong revocation needs mediation or terminating the component; some device access cannot be reclaimed in place.

## Resource Contracts

| Resource | Kernel Mechanism | Actual Boundary |
| :--- | :--- | :--- |
| Directory | Directory FD, broker `openat2` with beneath/no-magic-link policy, optional no-symlink/no-cross-mount policy | Resolution flags protect that operation only. Raw directory FDs need process-wide mount/DAC/Landlock restrictions too |
| Process | pidfd | Stable process reference, not unlimited authority: signaling/access still have permission checks; waiting is normally for children. The pidfd of a process that Melody started also [keeps it alive](03-linux-uapi.md#process-lifetime), so it never leaves the supervisor. Offer brokered monitor/signal methods rather than `pidfd_getfd` to apps |
| Memory | Size-sealed memfd or immutable sealed blob | Size seals prevent truncation, not modification or all mapping faults. Validate size/type/seals before mapping |
| GPU surface | dma-buf plus explicit fence and metadata | Buffer access, not trusted contents or revocation; validate dimensions, format, planes, offsets, strides and lifetime |
| Device | Pre-opened DRM/input FD | Device ioctls expose substantial authority. Primary DRM/input stay privileged; render-node access is an explicit trusted graphics profile |
| Service | Connected `AF_UNIX/SOCK_SEQPACKET` | Bounded typed RPC, with rights bound to the connection; no ambient discovery directory |
| Network | Dedicated net namespace and socket grants | No external interfaces/routes or inherited network sockets by default. Landlock also refuses to bind, connect or send over TCP and UDP. Its rights select ports, not addresses, so they are a second layer and not a firewall |

## Spawn Confinement

```mermaid
flowchart LR
    P["Approved policy"] --> S["Native launcher"]
    S --> N["Private mounts / identity / cgroup / FD allowlist"]
    N --> D["Drop setup authority + no_new_privs"]
    D --> L["Landlock + tested seccomp profile"]
    L --> E["Execute component"]
```

The detailed ordering and user-namespace barrier are in [03](03-linux-uapi.md#safe-spawn-boundary).

- Give components a minimal filesystem view: read-only runtime/native libraries and their generation, private temp/state, and narrowly selected devices. Avoid shared UIDs, broad `/proc`, host-root dirfds, ambient sockets and writable loader paths.
- The supervisor requires Landlock ABI v10 for UDP, handles every right of that ABI and grants only filesystem access. ABI v11 is not required: the launcher already sets `no_new_privs`. The launch fails if a granted directory is missing or the ABI is too old. Optional runtime paths may be absent.
- No TCP or UDP ports are granted. Signals and abstract UNIX sockets are scoped to the domain. For pathname UNIX sockets, `RESOLVE_UNIX` blocks connections outside the domain, even in a granted directory. It does not block connections within the domain, but creating a socket file separately requires `MAKE_SOCK`. Melody's `create` grant covers only regular files and directories.
- `LandlockDenialLog` reads a dedicated tracefs instance, not the audit log. The host writes a burst of up to 20 lines, then two lines per second, including the summaries that count the events not shown. A kernel event filter leaves out one kind of denial: .NET writing the names of its threads to `/proc/<pid>/task/<tid>/comm`. The trace is best effort, not a record of seccomp refusals.
- Landlock does not retroactively confine pre-opened files. `IOCTL_DEV` rights attach when a device is opened; a pre-opened device grant does not gain a per-ioctl sandbox merely by passing it to a confined child.[^landlock]
- Before exec, seccomp denies kernel administration, mounts, namespace creation, key rings and selected cross-process operations with `EPERM`. `clone3` returns `ENOSYS` so libc can fall back to flag-checked `clone`. Numbers above the pinned tables also return `ENOSYS` for supported ABIs. `SeccompProfileTests` checks the compiled filter against the reviewed list on both architectures. Keep `io_uring` policy consistent with [03](03-linux-uapi.md#io_uring-optional-performance-explicit-authority).
- Enforce cgroup memory/CPU/pids limits, FD limits, and IPC/buffer quotas. Bound logs and [crash reports](02-boot-and-self-hosting.md#crash-reports). Resource exhaustion is part of the isolation model.
- Reports can expose command lines and register values; full dumps also contain process memory. Root owns the directories (`0700`) and files (`0600`). Landlock denies apps access to them and to the [coredump socket](03-linux-uapi.md#core-dumps).
- Launch with an environment allowlist. Do not inherit `LD_PRELOAD`, loader search paths, CLR profiling/startup hooks, or arbitrary .NET host overrides from editable source/config.

Example **request**, resolved by trusted policy (not a grant):

```json
{
  "id": "melody.demo",
  "entry": "XenoAtom.Melody.DemoApp.dll",
  "use": {
    "directories": [{ "name": "app-data", "rights": ["read", "write"] }],
    "services": ["melody.graphics"]
  },
  "isolation": { "profile": "app", "network": "none", "memoryMiB": 256 }
}
```

## IPC: Safe Baseline, Then Shared Memory

Start with bounded `SOCK_SEQPACKET` requests and `SCM_RIGHTS`. Small copied control messages are simpler than a shared-memory protocol and avoid per-byte stream framing. Add shared rings for measured high-volume traffic, not every service call.

### Control Plane

- Version the protocol and cap packet size, FD count, outstanding requests, and connection count. Encode fields explicitly (fixed widths/endianness); `unmanaged` is not a portable wire format.
- A packet binds payload, correlation/transfer ID, expected FD types and exact FD count. Numeric FD values are local to the receiver and never wire handles.
- Receive with `MSG_CMSG_CLOEXEC`; reject `MSG_TRUNC`/`MSG_CTRUNC`, malformed ancillary data and unknown required fields. Close **all received FDs** on every rejection/cancellation path.
- Validate the actual received object and access mode, not its claimed type. Account for shared open-file-description state across `SCM_RIGHTS`; duplication does not attenuate it.
- Use nonblocking I/O and bounded queues. `EAGAIN` means backpressure, not drop-and-retry with duplicate effects. Define cancellation, response ordering and disconnect semantics; close/release all resources on peer death.

### Optional Shared-Ring Plane

```mermaid
flowchart LR
    A["Producer"] -->|"Release publish"| R["Bounded SPSC ring"]
    R -->|"Acquire snapshot"| B["Consumer"]
    A <-->|"Control / FD transfer"| C["SOCK_SEQPACKET"]
    C <--> B
    A --> W["eventfd wakeup"]
    W --> B
```

- Use one ring per direction with one writer per field, aligned atomic indices and checked length arithmetic. Validate monotonic progress and wraparound; reject impossible head/tail distances.
- Freeze capacity; verify `F_SEAL_SHRINK | F_SEAL_GROW`. Set `F_SEAL_SEAL` **last**, after the complete mapping/seal protocol is established.
- `MFD_NOEXEC_SEAL` adds `F_SEAL_EXEC`, locking file execute bits; it is not content immutability or a general prohibition on executable mappings. `F_SEAL_FUTURE_WRITE` leaves existing writable mappings writable. Immutable handoff needs `F_SEAL_WRITE` after writable mappings are removed, plus size seals.[^seals]
- A read-only mapping at the receiver does not stop the sender changing bytes. Copy untrusted headers **and security-sensitive payloads** into bounded private storage before validation/use, or accept an actually immutable blob. A `ReadOnlySpan` alone is not a TOCTOU defense.
- Keep local trusted consumer state; separate directional control/data mappings if write isolation is required. Do not expose a writable privileged control block to an untrusted peer.
- When full, return/await backpressure; never overwrite unread data. Use bounded spinning and an arm/recheck/sleep wakeup protocol to avoid lost notifications. Cancellation and peer death wake waiters and invalidate borrowed spans.
- Specify maximum message/lifetime, ring/control-channel ordering, and cleanup ownership. No raw pointers or managed layout assumptions cross the boundary.

## Security Acceptance

Authorization and confinement are implemented in `XenoAtom.Melody` (`CapabilityBroker`, `PolicyCatalog`, `SeqPacketChannel`, `SharedRingChannel`) and `XenoAtom.Melody.System` (`DefaultPolicyFactory`, `DemoAppLauncher`), and exercised by unit/Linux integration tests plus live QEMU verification of the confined `XenoAtom.Melody.DemoApp` (sealed `memfd` surface handoff, live frames rendered with software Vulkan without any device access, and verified denial of ambient paths, of a named UNIX socket open to every user, of UDP and of a mount syscall on Linux `7.3.10-0-lts` with Landlock ABI v11 and seccomp).

Test authorization independently of wrapper usage: filesystem/device/network denial, credential/endpoint routing, attenuation, revocation semantics, FD leaks, quota exhaustion, malformed/truncated IPC, ring wraparound, peer death and unavailable kernel features. Run the same suite with the pinned runtime and every supported substrate.

Package trust is not code confinement. MSBuild generators and local OS edits can intentionally change the trusted OS. Dev-channel access is admin-equivalent and must be disabled in non-dev images; see [06](06-build-qemu-and-mcp.md).

[^unix]: [Unix socket credentials and descriptor passing](https://man7.org/linux/man-pages/man7/unix.7.html).
[^landlock]: [Linux Landlock rights and limitations](https://docs.kernel.org/7.3/userspace-api/landlock.html).
[^seals]: [Non-executable memfd semantics](https://docs.kernel.org/7.3/userspace-api/mfd_noexec.html), [file seal definitions](https://man7.org/linux/man-pages/man2/F_GET_SEALS.2const.html), and the [Linux implementation](https://github.com/torvalds/linux/blob/v7.3/mm/memfd.c).
