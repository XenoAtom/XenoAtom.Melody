# 05 — Graphics, Input & .NET Runtime

V1 renders with Vulkan and presents through DRM/KMS, without X11 or Wayland. **Vulkan availability is not a guarantee of zero-copy scanout.** The cross-host baseline is software Vulkan plus an explicit CPU presentation copy.

## Display Paths

```mermaid
flowchart TB
    R["Shared Vulkan renderer / diagnostic UI"]
    R --> SW["Lavapipe offscreen image"]
    SW --> RB["Transfer to host-visible readback buffer"]
    RB --> CP["Copy rows into DRM dumb buffer"]
    R --> HW["Qualified hardware / Venus external-memory path"]
    HW --> DMA["Compatible dma-buf + explicit synchronization"]
    CP --> K["Atomic KMS presentation"]
    DMA --> K
    K --> OUT["Physical display or QEMU scanout"]
```

| Backend | Contract |
| :--- | :--- |
| `LavapipeDrmSwapchain` | Offscreen Vulkan render, wait for transfer completion, invalidate noncoherent mapped memory as needed, copy respecting Vulkan/KMS pitch and pixel format, present dumb buffer |
| `GbmVulkanSwapchain` | Qualify matching DRM/Vulkan device, external-memory import/export, format/modifier intersection, allocation requirements and fence support before enabling |

### Software Baseline

- `virtio-gpu` 2D with Lavapipe works without host Vulkan passthrough. Lavapipe needs its native dependency closure (often LLVM); do not infer support from the Mesa package name.
- Dumb buffers are CPU scanout buffers, **not generally Vulkan-importable images**. No guaranteed GBM/dma-buf import or linear-image scanout path exists for every driver.[^drm]
- Double-buffer and wait for page-flip completion before reuse. Honor device dirty/flush requirements so modified pixels reach the QEMU display.
- `simpledrm` is conditional firmware-framebuffer fallback, not an accelerator or a device guaranteed by QEMU direct-kernel boot. Probe connectors, modes and atomic properties; retain serial diagnostics when no scanout exists.

### Hardware / Venus Path

Query, do not assume, `VK_KHR_external_memory_fd`, `VK_EXT_external_memory_dma_buf`, modifier support, external semaphore handle types, KMS plane formats/modifiers and fence properties. Check all planes, offsets, stride, dedicated-allocation and ownership-transfer requirements.

Match the Vulkan physical device to the selected DRM node. A `dma-buf` FD alone does not prove scanout compatibility. Try atomic `TEST_ONLY` before modeset; use a render/copy fallback when import or direct scanout fails. Never reuse a BO until rendering and KMS consumption complete.[^dmabuf]

Venus is an optional qualified profile: QEMU, virglrenderer, guest Mesa/kernel, host Vulkan driver and host memory-sharing support must work together. `venus=on` alone is insufficient, and native Windows/macOS host-GPU passthrough is not the V1 baseline.[^venus]

### Display Ownership and Library Integration

- Select devices through sysfs/DRM capabilities, not fixed `card0`/`renderD128` names. Only the display host holds primary-node/master authority; clients may receive a separately authorized render-node grant.
- Keep kernel/build logs on serial. Where a Linux VT/fbcon exists, manage its graphics handoff and restore text on failure; do not assume a `simpledrm`/native DRM transition preserves the device.
- Handle hotplug/mode loss, master loss and restart. Release old generation device FDs before the replacement tries to become master.
- `XenoAtom.Melody.Graphics` implements the direct DRM Atomic KMS + Vulkan stack directly over `XenoAtom.Interop.libdrm`, `XenoAtom.Interop.libgbm`, and `XenoAtom.Interop.vulkan` (`DisplaySwapchainFactory`, `GbmVulkanSwapchain`, `LavapipeDrmSwapchain`, `VulkanQualification`, `DmaBufSurfaceImporter`, `DiagnosticSurfaceCanvas`, and `CompositorSurfaceTable`). `DisplaySwapchainFactory` probes strict explicit-sync `GbmVulkanSwapchain`, retries render-fence-synchronized GBM when `IN_FENCE_FD`/`SYNC_FD` is absent, retries `DRM_FORMAT_MOD_LINEAR` if a driver selects a disjoint compressed modifier, flushes dirty FBs on virtual DRM drivers (`virtio_gpu`), and falls back cleanly to `LavapipeDrmSwapchain` (`1280×720` scanout) on software hosts. Base Alpine `v3.25` images ship `mesa-dri-gallium` plus Vulkan ICDs for Venus (`mesa-vulkan-virtio`), Intel ANV, AMD RADV, NVIDIA NVK, ARM64 (`panfrost`/`freedreno`/`broadcom`), and Lavapipe; passing `--hw-gpu` adds `drm-hw` (`i915`/`xe`/`amdgpu`/`nouveau`/ARM64) kernel modules and pinned `/lib/firmware` GPU microcode. Headless CI runners without a Vulkan ICD skip native Vulkan readback tests cleanly (`VK_ERROR_INCOMPATIBLE_DRIVER`).

**V1a (implemented):** Trusted Stage 2 display host (`Melody.System`) with `DiagnosticSurfaceCanvas` and interactive keyboard/pointer console UI. **V1b (implemented):** Confined `XenoAtom.Melody.DemoApp` client submitting sealed `memfd` surfaces over `SOCK_SEQPACKET` + `SCM_RIGHTS` (`ClientSurfaceDescriptor`, checked by `ClientSurfaceValidator`), shown live on the dashboard, plus `DmaBufSurfaceImporter` for validated zero-copy hardware `dma-buf` client surface import.

### Application Rendering

The host stays on the direct interop bindings. Applications use `XenoAtom.Graphics` (Vulkan 1.3), an app-private library that is not part of the OS shared framework. `Melody.DemoApp` shows the path:

- `MelodySurfaceSwapchain` implements the `Swapchain` of `XenoAtom.Graphics`: each frame is rendered offscreen, read back and sent in a new sealed `memfd`. It needs no window system.
- The sandbox grants the driver manifests (`/usr/share/vulkan`) but no GPU device, so the app renders with Lavapipe. Without any Vulkan driver, it keeps its test pattern.
- The host chooses the size of the surface and paces the app: it acknowledges at most one frame per display interval, and the app renders the next one only after that. `ClientSurfaceFrame` copies the latest frame into memory allocated once, whatever the client submits.
- `XenoAtom.ShaderCompiler.Build` compiles the GLSL of `Shaders/` during the build and embeds the SPIR-V in the assembly. It is a build-only package: the OS image contains no shader compiler. An offline build in the guest needs the package in its `.nupkg` feed.

GPU rendering in applications needs a render-node grant and `dma-buf` surfaces with explicit synchronization; neither is connected to the app yet.

## Input

- Subscribe to uevents, enumerate sysfs and reconcile hotplug; read evdev events using the selected I/O backend.
- Handle `SYN_REPORT`, `SYN_DROPPED` state resync, partial reads, unplug, key-up and modifier/repeat state. Start with an explicit US keyboard mapping; layout/IME work is deferred.
- Discover absolute axis bounds with evdev ioctls and map them to the active output. QMP uses its own absolute coordinate range; `virtio-tablet` does not inherently produce pixel coordinates.
- Keep raw input and focus routing in the trusted host. Basic keyboard and pointer are V1; touchpad gestures may later use a separately reviewed native library.

## .NET Runtime Contract

| Topic | Design |
| :--- | :--- |
| Layered shared framework | `/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` (parented to `Microsoft.NETCore.App`) ships Melody OS framework assemblies once; both `Melody.System` and distributed user apps under `/melody/apps/<id>/` reference it via `.runtimeconfig.json` and trimmed `.deps.json` so standard `.NET` `hostfxr` resolves them with zero duplication |
| Shared pages | Read-only file-backed CoreCLR/JIT/assembly/R2R pages from `/usr/dotnet/shared/{Microsoft.NETCore.App,XenoAtom.Melody.App}` are shared across all running OS services and apps. Heaps, mutable runtime state, generated JIT code and many relocations remain per-process |
| Precompiled code | The builder compiles Stage 2, the shared framework and the services of the image ahead of time (ReadyToRun), for 6 MB more in the image. Only generic code over types of several assemblies is left for the JIT. A generation that the machine builds itself has IL only |
| NativeAOT seed | Cross-built per RID/libc directly from Windows, Linux, or macOS via `NativeAotCrossBuilder` (cached Zig + Alpine `musl`/`libgcc` APKs), producing a dynamically linked musl PIE (`/lib/ld-musl-<arch>.so.1`); dynamically linked dependencies must be in initramfs. NativeAOT does not mean static or thread-free |
| Updates | Restart the generation/process for reliable OS replacement. Collectible `AssemblyLoadContext` is cooperative, not a sandbox or a guarantee of native library unloading |
| Performance | Measure cold/warm startup, private/proportional memory and frame times. Do not promise fixed RSS or millisecond timings before profiling |

### Native Closure and Runtime Settings

- Include the loader/libc, libgcc/libstdc++ where required, ICU/data, OpenSSL/CA roots, timezone data, Vulkan loader/ICD JSON and graphics driver dependencies. Audit ELF dependencies **and** runtime `dlopen` paths. Include `libz`, compression, NSS or other libraries where the pinned artifacts actually require them; old .NET dependency lists are not authoritative for .NET 11.[^runtime-deps]
- Stage 1 uses invariant globalization. Stage 2 and the SDK use full ICU; do not globally set `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`. Minimal passwd/group/hosts data and writable HOME/temp must work without NSS services or distro daemons.
- Prefer stock musl/glibc allocators first. Global `mimalloc` preloading changes the native trust/ABI surface and is not an automatic fix. Tune stacks and allocation only from measured failures; `DOTNET_DefaultStackSize` does not configure every Mesa/LLVM-created pthread.
- Enable/test CoreCLR W^X with `DOTNET_EnableWriteXorExecute=1`. Linux CoreCLR uses memfd-backed double mapping in the current implementation; `/tmp` and `/dev/shm` need not become executable merely for JIT.[^doublemap]
- Keep general temp mounts `nodev,nosuid,noexec` initially; qualify SDK extraction/loading, memfd policy and seccomp. Isolate any required executable backing store. Test `vm.memfd_noexec` against the exact kernel/CLR: file-execution policy is not a substitute for mapping W^X.

## Performance and Diagnostics

- Target no per-frame/per-message allocation after warm-up; lifetime objects, cold setup and error reporting may allocate. Measure before introducing unsafe collections or custom allocators.
- Use bounded pooled/native buffers with explicit ownership. `stackalloc` is for small bounded data; registered async buffers must remain pinned until completion.
- Record frame time, copied bytes, allocations and I/O backlog. Start with ordinary/epoll I/O and introduce `io_uring` where it wins.
- Preserve bounded serial/kernel logs, managed exceptions, native exit signals, build logs and generation IDs. CoreCLR dump collection is optional and must be tested with its helper/dependencies and permissions; protect dumps as sensitive data.
- Screenshot acceptance must show a changing test pattern and input response. QMP capture depends on the display backend; optional guest readback can diagnose rendering but is not proof that KMS scanout works.

[^drm]: [Linux DRM dumb-buffer contract](https://docs.kernel.org/7.3/gpu/drm-uapi.html).
[^dmabuf]: [Linux dma-buf sharing and synchronization](https://docs.kernel.org/7.3/driver-api/dma-buf.html).
[^venus]: [Mesa Venus requirements](https://docs.mesa3d.org/drivers/venus.html).
[^runtime-deps]: [Microsoft's Alpine runtime dependencies](https://learn.microsoft.com/en-us/dotnet/core/install/linux-alpine#dependencies); qualify against the selected .NET 11 artifact.
[^doublemap]: [CoreCLR Unix double-mapping implementation](https://github.com/dotnet/runtime/blob/main/src/coreclr/minipal/Unix/doublemapping.cpp). Recheck the pinned runtime revision, not only `main`.
