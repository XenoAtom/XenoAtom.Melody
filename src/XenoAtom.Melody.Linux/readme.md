# XenoAtom.Melody.Linux usage contracts

The raw UAPI layer targets little-endian Linux x86_64 and AArch64. Kernel layouts and syscall numbers are architecture-specific; host-side layout/codec tests do not establish Linux runtime behavior.

- **FD ownership:** hold `OwnedFd.Borrow()` leases throughout synchronous calls and `FdPin` instances throughout asynchronous operations. Lease copies share one release token, so disposing any copy invalidates every copy. This requires a small allocation per lease. `Detach()` refuses active leases/pins and is serialized with disposal. Explicit `Dangerous*` SafeHandle APIs bypass these contracts.
- **Mappings:** keep a `MemoryMapping` alive and undisposed while any returned span/address is in use. Mapping address zero is distinct from a disposed mapping.
- **Spawn:** do not mutate `SpawnOptions` during `Spawn()`. Keep leases for every borrowed executable, mount namespace, cgroup, Landlock and mapped FD until return. With `MountNamespaceFd`, the child resolves `WorkingDirectory` and the executable in the joined namespace, unless the executable is specified by or relative to an explicit FD. Input lists are copied before native pointer/count pairs are constructed. See the [native launch contract](../native/xenoatom_melody_linux/readme.md).
- **Child lifetime:** by default a child outlives its parent, and the parent reaps it with `PidFd.WaitId`. With `CloneFlags.AutoReap | CloneFlags.NoNewPrivs | CloneFlags.PidFdAutoKill` (Linux 7.1), the child runs only as long as `SpawnResult.PidFd` is open. `PidFd.WaitForExit` returns its exit status, and `PidFd.WaitForReap` only waits for its end.
- **io_uring:** instance operations, including disposal, must not overlap. Overlap is rejected rather than accessing unmapped memory. Unsupported ring layouts are rejected by `TryCreate`; `SetupRaw` remains low-level. Partial submissions remain pending for the next enter. CQ overflow/task work is serviced even with no new SQEs.
- **Async resources:** raw SQEs and `RegisterBuffers` do not own application memory. Keep buffers pinned and FDs leased through terminal completion, including cancellation races. Drain operations before unregistration/disposal; closing a ring is not a synchronous cancellation barrier. Raw `RegisterFiles` inputs must be leased during registration; the kernel then holds independent references.
- **IPC:** `RecvMsg` owns received SCM_RIGHTS descriptors, sets CLOEXEC atomically and closes them on rejection. The standalone ancillary-data codec is pure: it never closes numeric descriptors. Netlink truncation is an error requiring caller resynchronization.
- **Network:** `RtNetlinkConnection` lists and changes cards, addresses and routes without waiting. `RtNetlinkEvents` only tells that something has changed: the kernel drops events when many come at once, so read the lists again after each one, `Clear()` first. `RtNetlink` stays separate and small, because it is part of PID 1. `NetworkNamespace` creates an empty network, and runs an action in it on a thread of its own: never call `setns` or `unshare` on a thread of the pool.
- **Clock:** `SystemClock.Adjust` corrects the clock slowly and tells the kernel that it is right. Only then does the kernel write the hardware clock, so call it after `Set` too.
- **Confinement:** Landlock refuses rights that the selected ABI (v1 to v11) cannot encode. `LandlockRestrictSelfFlags.ThreadSync` restricts every thread of the process; without it only the calling thread is restricted. Seccomp filters for x64 reject the unsupported x32 ABI. `SeccompFilterBuilder.Build(beforeDefault)` runs additional BPF checks on unmatched syscall numbers before returning the default action. Seccomp TSYNC failure is reported as `EBUSY`, not success. Credential/namespace mutation APIs operate on the calling thread: use the native launcher for child setup, not raw mutation of a running managed service.
- **Firmware variables:** `EfiVariables` needs `efivarfs` on `/sys/firmware/efi/efivars`. A write is complete when the firmware has stored it, and wears its flash memory. `EfiBootEntry` is an entry of the boot menu: `StoreFirst` puts it before all others, which stay.
- **Watchdog:** `Watchdog.Open` starts the timer. `Dispose` and the end of the process leave it running, so the machine is reset; only `Stop` ends it.
- **Typed ioctls:** size and direction must match the request encoding. Legacy requests that do not encode their payload correctly require the explicit raw `Invoke` API.
- **Native resolution:** configure the shim path before its first use. A configured path that cannot be loaded fails immediately rather than falling back to an ambient library. A library with another version of the interface, such as an old copy in an output folder, is refused with a `DllNotFoundException` that names it.

From the project root:

```sh
dotnet build -c Release -warnaserror src/XenoAtom.Melody.Linux.Tests/XenoAtom.Melody.Linux.Tests.csproj
dotnet test -c Release --no-build src/XenoAtom.Melody.Linux.Tests/XenoAtom.Melody.Linux.Tests.csproj
```

For Linux integration tests, provide `libxenoatom_melody_linux.so` for the process architecture through `XENOATOM_MELODY_LINUX_SHIM_PATH`. Run with the project's .NET 11 runtime; non-Linux hosts explicitly skip kernel-dependent tests.
