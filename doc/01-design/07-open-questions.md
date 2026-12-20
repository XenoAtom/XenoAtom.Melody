# 07 — Open Questions & Recommendations

This register tracks architectural decisions that remain open before implementation starts. Each item includes options and a **recommended default**.

---

## Q1. Initial Build-Time Substrate: Alpine (`musl`) vs Arch/Void (`glibc`)

Because `XenoAtom.Linux` and the C# OS layer are 100% libc-agnostic, V1 only needs **one** active build-time feed—and can switch later without changing C# OS code.

- **Option A — Alpine Linux (`musl` + `mimalloc`):** Smallest base (~1 MB libc), clean split packages, simple HTTP `APKINDEX.tar.gz` + `.apk` tarballs, zero `systemd`, full Mesa (`RADV`/`ANV`/`NVK`/Lavapipe/Venus), official `.NET` `linux-musl` builds. Trade-off: no proprietary NVIDIA host driver.
- **Option B — Arch Linux Archive (`glibc >= 2.34`):** Date-pinned reproducible snapshots (`archive.archlinux.org`), flat `/usr/lib`, freshest Linux 6.12+/Mesa/Vulkan, and proprietary NVIDIA available later. Trade-off: packages include headers/docs to strip on extract, slightly more careful dependency pruning to skip `systemd`.
- **Option C — Void Linux (`glibc`):** Cleanly split packages like Alpine, zero `systemd`, `.xbps` `.tar.zst` archives. Trade-off: no date-pinned archive mirror out of the box.

> **Recommendation:** **Option A (Alpine `musl` + `mimalloc`) for V1 bring-up**, with a clean `ISubstrateFeed` interface in `XenoAtom.Melody.Builder` so Arch Archive (`glibc`) can be added later if proprietary NVIDIA/CUDA becomes a priority.

---

## Q2. First-Boot Self-Compilation vs Fast Dev Loop

Compiling the entire OS on first boot validates true self-hosting, but full cold `dotnet build` inside QEMU takes ~15–45 seconds, which would slow down tight edit-test iterations.

- **Option A — Always compile inside the guest on boot:** Purest self-hosting, slower agent iteration.
- **Option B — Dual mode (Self-Host default + Dev-Loop fast path):** Production/release images ship source-only and compile on first boot (`gen-0001`). Dev mode mounts a cached `virtio-blk` substrate + persistent `/melody/obj` disk and pushes modified files over `virtio-serial` (with optional `--prebuilt` binaries for ~1–2 s restarts or incremental in-guest rebuilds in ~2–3 s).

> **Recommendation:** **Option B.** Keep self-hosting tested continuously in CI and milestone checks, while giving coding agents a 2-second dev loop.

---

## Q3. NativeAOT PID 1 Cross-Linking on Windows/macOS (Zero Prerequisites)

Official .NET NativeAOT requires a Linux ELF linker and target sysroot when publishing `linux-musl-x64` / `linux-x64` / `arm64` from Windows or macOS.

- **Option A — Direct official Zig download in `XenoAtom.Melody.Builder`:** Builder downloads the official SHA256-pinned Zig release into `.melody-cache/zig/` and invokes `zig cc` directly for both `libxenoatom_linux.so` and NativeAOT `CppLinker`. Zero third-party NuGet wrappers, zero Docker/WSL2 required.
- **Option B — `PublishAotCross.Tools` NuGet package:** Integrates directly with `dotnet publish`, but introduces third-party community NuGet packages (`PublishAotCross.Tools` / `Vezel.Zig.Toolsets`) into the build graph.
- **Option C — Require Docker / WSL2:** Heavyweight prerequisite; violates "do not assume anything installed."

> **Recommendation:** **Option A.** SHA256-pinned first-party Zig invoked by `XenoAtom.Melody.Builder` (and optional MSBuild hook) satisfies both zero-prerequisites and strict supply-chain trust.

---

## Q4. Permanent NativeAOT PID 1 Supervisor vs `execve` Handoff to CoreCLR

- **Option A — Keep NativeAOT as permanent PID 1 supervisor:** PID 1 spawns CoreCLR `Melody.System` as PID 2, watches it via `pidfd`, performs automatic crash rollback to `/melody/bin/previous`, and supports live OS rebuilds without rebooting the kernel. Memory overhead: ~3–5 MB RSS.
- **Option B — NativeAOT PID 1 `execve`s into CoreCLR PID 1:** Saves ~3 MB RAM, but any unhandled crash in user-modified OS code triggers an immediate Linux kernel panic and prevents automatic in-place rollback.

> **Recommendation:** **Option A.** In a self-modifying OS, crash isolation and automatic rollback in PID 1 are far more valuable than 3–5 MB of RAM.

---

## Q5. V1 Disk Root and Writable Partition Format (Pure C# Creation)

`LTRData.DiscUtils.Fat` formats GPT + FAT32 EFI partitions natively in pure C# on Windows/macOS/Linux, while `LTRData.DiscUtils.Ext` is read-only and cannot create `ext4` images from Windows.

- **Option A — FAT32 ESP + Pure-C# EROFS Read-Only Substrate + First-Boot Writable Data Partition:** ESP (FAT32 via `DiscUtils`) holds kernel + `initramfs.cpio.zst`; read-only substrate (`usr/lib`, `.NET SDK`, `packages`) lives in a simple uncompressed/LZ4 **EROFS** partition written in pure C# (~300 LOC, native in Linux 6.12); writable `/melody/src`, `/melody/bin`, `/melody/state` live on a partition formatted on first boot (or FAT32/ext4 via a minimal pure-C# formatter).
- **Option B — FAT32 ESP + Large `initramfs` (dev) + Writable Partition:** Simpler for M2–M4 (boots directly via `-kernel`/`-initrd` + `virtio-blk` FAT32 disk + `virtio-serial` sync), deferring EROFS/ext4 formatting to M5.
- **Option C — Bundle `mke2fs` native tool on host:** Breaks the pure-C# cross-platform builder goal on Windows.

> **Recommendation:** **Option B for M2–M4, evolving into Option A for M5.** Keeps early bring-up effortless while giving V1 a clean, immutable EROFS substrate + persistent writable data disk built 100% in C#.

---

## Q6. Kernel Module Loading: Pure C# `finit_module` vs `XenoAtom.Interop.libkmod`

Stage 1 (`initramfs`) needs to load VirtIO, NVMe, and DRM kernel modules before mounting root storage.

- **Option A — Pure C# `modules.dep` resolver + `XenoAtom.Linux` `finit_module`:** ~150 lines of C# parsing `modules.dep` (plus decompression for `.ko.zst`/`.ko.gz`), calling `finit_module` directly. Eliminates `libkmod.so` (and its zlib/zstd/xz C deps) from `initramfs`.
- **Option B — `XenoAtom.Interop.libkmod`:** Reuses existing bindings and handles every `modprobe` edge case (aliases, softdeps, blacklists), at the cost of shipping `libkmod.so` in `initramfs`.

> **Recommendation:** **Option A for Stage 1 boot** (known short list of storage/virtio modules via `modules.dep` + `finit_module`), with optional `modules.alias` parsing in Stage 2 `DeviceRegistry` (or `libkmod` only if complex bare-metal PCI alias matching demands it later).

---

## Q7. V1 Graphics & Compositor Scope

- **Option A — Phased V1 (V1a Single-Process DRM/Vulkan → V1b Multi-Process `dma-buf` Compositor):** V1a validates full DRM Atomic KMS + Vulkan (`LavapipeDrmSwapchain` + `GbmVulkanSwapchain`) + `evdev` input + `XenoAtom.Graphics` dev shell first; V1b adds multi-process `dma-buf` + `sync_file` surface composition over Melody IPC.
- **Option B — Multi-process compositor from day one:** Delays first pixels and mixes graphics bring-up with IPC/FD-passing debugging.

> **Recommendation:** **Option A.** Getting verified Vulkan pixels on screen + MCP screenshots early dramatically accelerates everything built afterward.

---

## Q8. Monorepo vs Multi-Repo Layout for `XenoAtom.Linux` and `XenoAtom.Qmp`

- **Option A — Single monorepo (`XenoAtom.Melody`) during V1:** All libraries (`XenoAtom.Linux`, `XenoAtom.Melody`, `XenoAtom.Qmp`, `XenoAtom.Qmp.McpServer`, `XenoAtom.Melody.Builder`) live in `src/XenoAtom.Melody.slnx` with clean project boundaries and independent NuGet metadata.
- **Option B — Separate Git repositories immediately:** Adds NuGet version-bump friction while APIs are still rapidly co-evolving.

> **Recommendation:** **Option A for V1**, keeping `XenoAtom.Linux` and `XenoAtom.Qmp` strictly free of Melody-specific dependencies so they can be published to NuGet or split into standalone repos cleanly once stable.

---

## Q9. QEMU Acquisition in the Dev Loop

- **Option A — Auto-detect installed QEMU first, with opt-in pinned portable download (`melody-builder fetch --qemu`):** Plain `dotnet build` stays instant with zero large downloads; running `melody-builder run` detects system QEMU (`PATH` / standard install paths) and offers/triggers automatic download of a pinned portable QEMU build if absent.
- **Option B — Unconditionally download QEMU on `dotnet build`:** Adds ~200+ MB download overhead and violates fast offline `dotnet build`.

> **Recommendation:** **Option A.** Keeps `dotnet build` fast and clean while ensuring zero-setup execution via `melody-builder` when QEMU is not pre-installed.

---

## Q10. CoreCLR Runtime Hosting in Stage 2 (`dotnet` CLI vs Direct `hostfxr` Embedding)

- **Option A — Spawn `dotnet /melody/bin/current/XenoAtom.Melody.System.dll`:** Zero custom C/hostfxr glue; uses the exact `.NET 11` host already shipped with the SDK, keeping Stage 1 NativeAOT tiny and trivial to debug.
- **Option B — Embed `libhostfxr.so` directly inside PID 1:** Saves one tiny `dotnet` apphost exec, but couples PID 1 directly to CoreCLR's lifetime (losing PID 1 crash isolation) unless forked anyway.

> **Recommendation:** **Option A** (spawn `dotnet` apphost or a tiny native apphost child via `xenolinux_spawn`). Simple, standard, and preserves PID 1 crash isolation.
