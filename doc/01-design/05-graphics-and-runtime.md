# 05 — V1 Graphics (DRM/Vulkan) & .NET Runtime

V1 boots directly into **DRM/KMS + Vulkan graphics** with zero X11 and zero Wayland dependency, alongside a working **`.NET 11` SDK and shared CoreCLR runtime** inside the OS.

## Direct DRM/KMS + Vulkan Display Architecture

Melody's display service owns `/dev/dri/card0` (DRM master) and drives monitors directly via **DRM Atomic KMS**, exposing a single `IDisplaySwapchain` abstraction over two concrete scanout backends:

```mermaid
flowchart TB
    APP["Melody Shell / Vulkan Verification App (XenoAtom.Graphics + XenoAtom.ShaderCompiler)"]
    COMP["XenoAtom.Melody.Graphics: DrmDevice + KmsOutput + IDisplaySwapchain"]

    subgraph HW["Path A: Hardware GPU & QEMU Venus (Zero-Copy)"]
        GBM["libgbm (GBM_BO_USE_SCANOUT | RENDERING)"]
        DMA["dma-buf + VK_EXT_image_drm_format_modifier"]
        SYNC["Explicit sync: VK_KHR_external_semaphore_fd + sync_file"]
    end

    subgraph SW["Path B: Universal Fallback (Lavapipe on virtio-gpu / simpledrm)"]
        LVP["Mesa Lavapipe (Vulkan 1.4 CPU rasterizer)"]
        DUMB["DRM Dumb Buffer (linear scanout) + mapped/imported buffer"]
    end

    KMS["DRM Atomic KMS (drmModeAddFB2WithModifiers + drmModeAtomicCommit)"]
    OUT["Physical Display / QEMU virtio-gpu Framebuffer"]

    APP --> COMP
    COMP -->|"RADV / ANV / NVK / Venus"| HW --> KMS
    COMP -->|"Lavapipe / software"| SW --> KMS
    KMS --> OUT
```

### Why Dual Scanout Paths Matter

| Backend | Hardware / VM Target | Mechanics | Zero-Copy? |
| :--- | :--- | :--- | :---: |
| **`GbmVulkanSwapchain`** (Path A) | AMD (`RADV`), Intel (`ANV`), NVIDIA (`NVK`), ARM, QEMU Linux/WSL2 with `virtio-gpu` Venus (`venus=on`) | Allocates scanout BO via `XenoAtom.Interop.libgbm`, imports `dma-buf` + DRM format modifier into Vulkan (`VK_EXT_external_memory_dma_buf`, `VK_EXT_image_drm_format_modifier`), synchronizes page flips with `sync_file` fences, commits via `drmModeAtomicCommit`. | **Yes** |
| **`LavapipeDrmSwapchain`** (Path B) | Windows QEMU (`whpx`), macOS QEMU (`hvf`), headless Linux CI, `simpledrm` | Renders via Mesa Lavapipe (`mesa-vulkan-swrast`) into linear host-visible Vulkan images (or imported `dma-buf`/dumb buffer), presents via DRM Atomic KMS page flips (`DRM_IOCTL_MODE_CREATE_DUMB` + `drmModeAtomicCommit`). | Linear zero/single-copy |

Both paths exercise the **exact same Vulkan rendering code** (`XenoAtom.Interop.vulkan`, `XenoAtom.Graphics`, SPIR-V shaders from `XenoAtom.ShaderCompiler`) and DRM Atomic KMS display loop—ensuring Windows/macOS QEMU development matches bare-metal GPU behavior.

### Multi-Process Graphics (V1b Evolution)

- **V1a (Boot & Vulkan Bring-up):** Single-process display host running `XenoAtom.Graphics` + built-in Vulkan diagnostics / developer overlay (FPS, GPU driver info, DRM mode, `.NET` SDK self-test status, live input cursor/keys).
- **V1b (Multi-Process Compositor):** Client apps receive only a `/dev/dri/renderD128` render capability (never DRM master) and a compositor `ServiceEndpoint`. Clients render into Vulkan images exported as `dma-buf` FDs and send `{ dmaBufFd, modifier, stride, syncFenceFd }` to the compositor via `SCM_RIGHTS` for zero-copy compositing or direct full-screen scanout.

## Input Pipeline (`XenoAtom.Melody.Input`)

- Discovers `/dev/input/event*` devices dynamically via `NETLINK_KOBJECT_UEVENT` + `sysfs`.
- Reads `input_event` structs directly in C# using `XenoAtom.Linux.Devices.Evdev` multiplexed inside the compositor's `io_uring` loop—no `libinput` required for V1 keyboard + `virtio-tablet` absolute pointer (optional `libinput` later for laptop touchpads/gestures).
- Explicitly supports **absolute pointer axes (`ABS_X`, `ABS_Y`)** so QEMU's `virtio-tablet-pci` maps MCP pixel coordinates 1:1 with zero drift.

## .NET 11 Runtime & Performance Architecture

### CoreCLR Sharing vs NativeAOT

| Property | Stage 1 (`Melody.Bootstrap`, NativeAOT) | Stage 2+ (`Melody.System` & Apps, CoreCLR JIT) |
| :--- | :--- | :--- |
| **Memory sharing** | Single tiny PID 1 process (~3–5 MB RSS) | Single `mmap`'d copy of `libcoreclr.so`, `libclrjit.so`, and ReadyToRun BCL across all processes |
| **Startup latency** | <50 ms to PID 1 `Main()` | ~50–150 ms with R2R; Tiered JIT + Dynamic PGO optimizes for host CPU (AVX2/AVX-512/NEON) |
| **Dynamic loading** | Static only | Collectible `AssemblyLoadContext` enables hot-reloadable modules & clean unloading (bypasses `musl` `dlclose()` no-op) |
| **Cross-OS build** | Cross-linked via Zig | Pure IL compiles on Windows/macOS/Linux with zero native toolchain |
| **Self-hosting** | Invokes `.NET 11` SDK offline | Full Roslyn / MSBuild / `dotnet build` / `dotnet test` inside Melody |

### Runtime Native Requirements & Tuning

- **Globalization (ICU):** Stage 1 (`Melody.Bootstrap`) uses `InvariantGlobalization=true` to stay tiny. Stage 2 (`Melody.System` and `.NET` SDK) ships `icu-libs` + `icu-data-full` for full Unicode/locale support.
- **TLS / Crypto:** Ships `openssl` (`libssl.so.3` + `libcrypto.so.3`) and Mozilla CA bundle (`/etc/ssl/certs/ca-certificates.crt`).
- **`musl` Allocator Hardening:** When using the Alpine `musl` substrate, `mimalloc` is preloaded/configured globally for native allocations so Mesa/LLVM shader compilation avoids `mallocng`'s multi-threaded lock contention (7–13× speedup in native multithreaded workloads). Managed C# heaps remain on the .NET GC.
- **Thread Stacks:** CoreCLR PAL automatically sets managed thread stacks to 1.5 MB on `musl` (`DOTNET_DefaultStackSize`); if Mesa/LLVM internal threads require larger stacks on `musl`, a 1-line `musl` default-stack patch or `mimalloc` build keeps full ABI compatibility.
- **W^X Support:** `/tmp` and `/dev/shm` are mounted without `noexec` where CoreCLR requires dual-mapped `W^X` (`DOTNET_EnableWriteXorExecute=1`), while IPC `memfd`s strictly enforce `MFD_NOEXEC_SEAL`.

### Performance & Allocation Engineering Rules

Every hot path in `XenoAtom.Linux` and `XenoAtom.Melody` obeys strict allocation discipline:

- **Zero heap allocations per frame / per syscall / per IPC message:** Use `Span<T>`, `ReadOnlySpan<byte>`, `stackalloc`, `ArrayPool<T>`, and blittable `unmanaged` structs.
- **Value-type & native collections:** Use `XenoAtom.Collections` (`UnsafeList<T>`, `UnsafeDictionary<TKey, TValue>`) and `XenoAtom.Allocators` (TLSF allocator) for GPU memory sub-allocation, command queues, and fixed-size ring buffers.
- **Zero-allocation structured logging:** Use `XenoAtom.Logging` interpolated handlers writing directly into ring buffers / serial console / `virtio-serial` without string formatting allocations.
- **Batched kernel interaction:** Prefer `io_uring` batched submissions with registered buffers/files over repeated per-item syscalls.
