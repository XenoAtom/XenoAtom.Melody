# 07 — Open Questions & Recommendations

Recommendations are not implemented guarantees. Resolve the delivery gates below before committing to a V1 schedule.

**Fixed:** The OS is **Melody**. No traditional runtime userland. Use **prebuilt distro kernel + matching modules + firmware**; no kernel/module compilation. Ship OS/first-party C# sources and build the managed OS offline before its first launch.

## Key Delivery Gates at a Glance

| Gate | Decision | Options | Recommendation |
| :--- | :--- | :--- | :--- |
| **[Q1](#q1-initial-feed-and-kernel-flavor)** | Primary substrate & kernel | Alpine (`musl`) `linux-lts`/`linux-virt` vs Arch/Void (`glibc`) | Alpine (`musl`, stock allocator) + `linux-lts` (or qualified `linux-virt` for VMs); glibc smoke test |
| **[Q3](#q3-nativeaot-seed-on-windowsmacos)** | NativeAOT `/init` on Win/macOS | First-party Linux-CI seed vs QEMU build appliance vs experimental Zig cross-link | Pinned Linux-CI seed + optional builder-managed Linux QEMU appliance |
| **[Q5](#q5-persistent-storage-with-a-managed-builder)** | Durable V1 filesystem | Pinned Linux-CI ext4 template vs managed ext4/EROFS writer vs tmpfs-only | Tmpfs bring-up; pinned first-party ext4 template placed into GPT for durable V1 |
| **[Q7](#q7-graphics-scope-and-host-acceleration)** | V1 Vulkan on Win/macOS | Lavapipe + CPU copy to dumb-buffer KMS vs requiring host GPU acceleration | Software Vulkan (Lavapipe) cross-host baseline; hardware/Venus separately qualified |
| **[Q9](#q9-qemu-acquisition)** | QEMU distribution | Pinned per-host bundles vs system QEMU only | Pinned per-host bundles/firmware (fetched on demand) + explicit system-QEMU override |
| **[Q12](#q12-standalone-uefi-boot)** | Standalone UEFI disk boot | Minimal approved EFI loader vs EFI stub + firmware NVRAM entry | Direct QEMU boot for dev; minimal approved EFI loader (`BOOTX64`/`BOOTAA64`) for disks |

---

## Q1. Initial Feed and Kernel Flavor

- **Options:** Alpine (`musl`, smallest base, split packages) vs Arch Archive / Void (`glibc`, broader proprietary/NVIDIA compatibility).
- **Recommend:** Alpine with stock allocator; `linux-lts` for wider hardware support, or qualified `linux-virt` for VMs. Keep an alternate `glibc` smoke test, not two full OS variants.
- **Validate:** Per-architecture SDK/native closure, driver inventory and strict sandbox features. Change prebuilt flavor/feed when needed; no custom kernel or speculative allocator/libc patch.

## Q2. First-Boot Build Versus Fast Iteration

- **Options:** Always cold-build in guest on every boot vs dual mode (source-first acceptance + persistent intermediates / opt-in prebuilt dev mode).
- **Recommend:** Source-first acceptance, persistent intermediates normally, explicitly marked prebuilt dev mode. Include first-party dependency source snapshots, not only NuGet binaries.
- **Validate:** Cold offline/no-shell build, warm rebuild, cache invalidation and failed-build recovery. Measure accelerated and TCG timings.

## Q3. NativeAOT Seed on Windows/macOS

- **Options:** (A) Pinned first-party Linux-CI `/init` seed (+ local Linux QEMU appliance), (B) mandatory Linux QEMU build appliance on every host build, (C) experimental direct cross-OS linking.
- **Recommend:** Pin a first-party `/init` seed built in Linux CI; include source/build recipe. Offer a builder-managed Linux QEMU appliance for local rebuilds. Zig can build the shim; direct cross-OS NativeAOT remains experimental.
- **Approve:** This seed exception to the in-guest managed self-build. If every host image build must rebuild `/init`, the automated Linux appliance becomes mandatory. Neither route compiles Linux.

## Q4. PID 1 and Stage 2 Hosting

- **Options:** Permanent NativeAOT PID 1 supervisor launching `dotnet` vs `execve`/embedded `hostfxr` inside PID 1.
- **Recommend:** Permanent NativeAOT supervisor; spawn the shipped `dotnet` with an exact generation DLL. No embedded `hostfxr` or fixed “PID 2.”
- **Validate:** All-child reaping, signal compatibility, bounded retries, durable activation records, and first-boot recovery without a prior generation.

## Q5. Persistent Storage with a Managed Builder

- **Options:** (A) Pinned first-party ext4 template created in Linux CI and placed into GPT by C#, (B) fund a pure-C# ext4/EROFS writer before M5, (C) tmpfs-only nonpersistent V1.
- **Recommend:** Tmpfs for bring-up. For durable V1, import a **pinned first-party ext4 template**, created in Linux CI with explicit size/features/provenance. C# places it into GPT; provisioning populates it through kernel filesystem APIs.
- **Approve:** A preformatted artifact/host-CI formatter exception, or fund a managed writer before M5. No formatter runs inside Melody.
- **Validate:** Capacity/UUID handling, interrupted provisioning and recovery without repair CLI tools. A blank template is not a populated immutable substrate image.
- **Reject assumptions:** GPT/FAT support implies ext4 formatting; FAT preserves Unix metadata; EROFS is a trivial writer or enabled in every kernel. EROFS stays optional.

## Q6. Prebuilt Modules and Discovery

- **Options:** Builder-resolved boot dependency/firmware list + `finit_module` vs bundling `libkmod.so` via `XenoAtom.Interop.libkmod`.
- **Recommend:** Builder-resolved boot dependency/firmware list + `finit_module`; host-decompress modules. Add hotplug aliases later; `libkmod` only if needed.
- **Validate:** Kernel release/signatures, built-ins/softdeps, `.ko.gz`/`.ko.xz`/`.ko.zst`, missing install-generated metadata, early storage dependencies and firmware paths.

## Q7. Graphics Scope and Host Acceleration

- **Options:** Software Vulkan (Lavapipe) cross-host baseline + optional qualified hardware/Venus vs requiring host-GPU acceleration on Windows/macOS in V1.
- **Recommend:** Single display host: Lavapipe offscreen → CPU copy → dumb-buffer KMS. Then qualify hardware/Venus and client surface sharing.
- **Approve:** Software Vulkan as the native Windows/macOS V1 baseline. If “Vulkan access” requires host-GPU acceleration everywhere, feasibility remains unresolved.
- **Validate:** Visible changing screenshots, input, fences, restart/hotplug and fallback when import/modifiers are unavailable. Existing `XenoAtom.Graphics` needs a DRM adapter.

## Q8. Project Boundaries

- **Options:** Single monorepo with independent project boundaries vs separate repos for `XenoAtom.Linux` / `XenoAtom.Qmp` immediately.
- **Recommend:** Monorepo; independent Linux/QMP libraries. Keep guest sync/serial in Builder and host tools outside the guest build. JSON/BCL config first.
- **Validate:** Bootstrap avoids graphics/SDK-hosting dependencies; project boundaries do not become speculative service abstractions.

## Q9. QEMU Acquisition

- **Options:** Pinned per-host QEMU bundles fetched on demand (+ system override) vs requiring user-installed QEMU.
- **Recommend:** Lock per-host bundles/firmware; fetch for explicit image/run work, not plain build. Support imported offline cache and an explicit system-QEMU override.
- **Approve:** A redistributable source/build pipeline for each host; upstream has no uniform official portable bundle.
- **Validate:** Acceleration permissions and TCG fallback. No silent host virtualization changes or public QMP endpoints.

## Q10. Sandbox Baseline and `io_uring`

- **Options:** Distinct host UIDs + Landlock ABI v6 (fail closed) + denied app `io_uring` vs immediate user/PID namespaces and exposed app `io_uring`.
- **Recommend:** Strict Landlock ABI v6 profile, failing closed for untrusted apps; retain trusted serial recovery. Distinct host UIDs first; user/PID namespaces need mapping/reaper tests.
- **Validate:** Policy holds without wrappers. Deny app `io_uring` initially; later restricted-ring and epoll profiles must preserve confinement.

## Q11. Offline SDK and Trust Closure

- **Recommend:** Explicit supported managed graph, local `.nupkg` feed, writable cache, isolated workers, injected versions rather than Git/MinVer. ICU for SDK/System; invariant bootstrap only.
- **Validate:** No shell/native-tool launch; include older-TFM packs required by sibling projects. Resolve `XenoAtom.ShaderCompiler`'s current `Silk.NET.Shaderc.Native` dependency through the pinned feed; inspect transitive outputs.

## Q12. Standalone UEFI Boot

- **Options:** Minimal approved EFI loader (`BOOTX64.EFI`/`BOOTAA64.EFI`) passing initrd + cmdline vs EFI kernel stub relying on firmware NVRAM boot entries.
- **Recommend:** Direct QEMU boot for development; an approved minimal EFI loader supplying initrd/command line for portable disks.
- **Approve:** Loader artifact, trust/license/build path. A configured firmware entry alone is not a removable-media boot solution.
- **Validate:** x64/arm64 boot with blank firmware variables, correct fallback path and kernel EFI support. Secure Boot/verified boot remains post-V1.

## Q13. IPC Complexity and Revocation

- **Options:** Bounded `SOCK_SEQPACKET` + `SCM_RIGHTS` first, adding shared rings where measured vs shared-memory rings everywhere from day one.
- **Recommend:** Seqpacket RPC first; rings for measured trusted traffic; immutable blobs or bounded copies across hostile boundaries. Revocation applies only to mediated operations.
- **Validate:** Credentials/FDs, malformed-input cleanup, backpressure, wakeups, wraparound, peer death and quotas on both architectures.

## Q14. Network, Time and Diagnostics

- **Recommend:** Offline operation + loopback, monotonic deadlines, UTC RTC checks, kernel entropy/`virtio-rng` and bounded diagnostics. Defer DHCP/DNS management/NTP.
- **Validate:** Build/dev tooling without a NIC; report invalid wall time rather than disabling certificate validation. Qualify native dump helpers and protect dumps/dev channels.
