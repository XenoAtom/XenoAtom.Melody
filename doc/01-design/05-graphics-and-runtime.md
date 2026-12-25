# 05 — Graphics & .NET Runtime

Melody draws with Vulkan or with the CPU and shows the result with DRM/KMS, without X11 or Wayland. Apps draw, and [`melody.display`](../02-services/06-display-and-input.md) owns the screen: that document says what it does with an image and with an app that misbehaves. This one says what it builds on.

## From an App to the Screen

```mermaid
flowchart LR
    GPU["App that draws with a GPU"] -->|"dma-buf + fence"| D
    SW["App that draws with the CPU or llvmpipe"] -->|"sealed memfd"| D
    D["melody.display: checks each image"]
    D -->|"Direct: the buffer of the app"| K["Atomic KMS"]
    D -->|"Drawn: by the GPU of the display"| K
    D -->|"Copied: into a dumb buffer"| K
    K --> OUT["Monitor or window of QEMU"]
```

`XenoAtom.Melody.Graphics` contains what the display needs: `Drm` finds the cards and their modes, `Surfaces` checks the images and keeps their order, and `Screens` chooses the way and presents.

| Machine | Way | State |
| :--- | :--- | :--- |
| QEMU with `virtio-gpu` (`--gpu sw`, all hosts) | Copied. The apps draw with llvmpipe or the CPU | Each boot test uses it |
| `vkms` and `vgem`, the test drivers of the kernel | All three | The [Linux tests](06-build-qemu-and-mcp.md#boot-tests) use them. The GPU of the display is llvmpipe there, which only reads images without a layout of their own (linear) |
| QEMU with Venus (`--gpu venus`, Linux host) | Direct or drawn | Not tried yet |
| A real graphics card (`--hardware`) | Direct or drawn | Melody has run on a real x64 PC. The way that its card uses is not checked yet |

### Cards

- **A card is found by what it can do**, never by a name such as `card0`: its driver tells its name (`DRM_IOCTL_VERSION`), its connectors, planes and formats. The number of a card can change with each boot.
- **Atomic KMS is required.** The display skips an output that lacks one of the properties it needs.
- **The screen of the firmware comes last.** Its driver `simpledrm` only keeps the picture that the firmware has set up, so any other card with a monitor wins. The devices service loads it after the drivers of the cards, when none of them has taken this screen. For x64, it is built into the kernel.
- **Only the display opens a card** (`/dev/dri/card*`). An app can get a render node (`/dev/dri/renderD*`), which draws but cannot change the screen.

### Buffers and Fences

- **A dma-buf proves nothing.** That a GPU can draw into a buffer does not mean that the screen can show it. The display compares its format and its layout (modifier) with those of the plane, and asks the card with `TEST_ONLY` before it shows it.[^dmabuf]
- **Dumb buffers are for the CPU.** No driver promises that a GPU can use them.[^drm] There are two of them, and the display writes only into the one that is not on the screen. `virtio-gpu` also has to be told which part has changed.
- **Two kinds of fences count:** the one that an app sends with an image, and those that the kernel keeps for the buffer. A buffer goes back to the app only when the card shows another one.

### Drawing in an App

An app uses [`XenoAtom.Melody.Surfaces`](../02-services/01-writing-a-service.md#apps-on-the-screen) and needs no window system.

- **With the GPU:** `XenoAtom.Graphics` (Vulkan 1.3) belongs to the app and is not in the shared framework. The images are dma-bufs when the driver can share them, and shared memory otherwise, as with llvmpipe.
- **Shaders are compiled by the build.** `XenoAtom.ShaderCompiler.Build` puts the SPIR-V into the assembly, so the image has no shader compiler. A build without a network needs this package in its folder of packages.

### Drivers in the Image

- **Vulkan** is the only interface to a GPU. The image has the drivers for Venus, Intel (ANV), AMD (RADV), NVIDIA (NVK) and llvmpipe, and on ARM64 those for `panfrost`, `freedreno` and `broadcom`.
- **The kernel drivers of real cards** (`i915`, `xe`, `amdgpu`, `nouveau` and those of ARM64) and their firmware come with `--hardware`.
- **Venus** gives the VM the GPU of the host. It needs a Linux host where QEMU, virglrenderer, the driver of the host and shared memory work together: `venus=on` alone is not enough.[^venus] QEMU on Windows and macOS has nothing like it.

## .NET Runtime Contract

| Topic | Design |
| :--- | :--- |
| Layered shared framework | `/usr/dotnet/shared/XenoAtom.Melody.App/<version>/` (parented to `Microsoft.NETCore.App`) ships Melody OS framework assemblies once; `Melody.System`, the services and the apps reference it via `.runtimeconfig.json` and trimmed `.deps.json` so standard `.NET` `hostfxr` resolves them with zero duplication |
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
- A screenshot proves that the screen works only when it comes from outside, through QMP. What the display itself reads back shows only what it has drawn.

[^drm]: [Linux DRM dumb-buffer contract](https://docs.kernel.org/7.3/gpu/drm-uapi.html).
[^dmabuf]: [Linux dma-buf sharing and synchronization](https://docs.kernel.org/7.3/driver-api/dma-buf.html).
[^venus]: [Mesa Venus requirements](https://docs.mesa3d.org/drivers/venus.html).
[^runtime-deps]: [Microsoft's Alpine runtime dependencies](https://learn.microsoft.com/en-us/dotnet/core/install/linux-alpine#dependencies); qualify against the selected .NET 11 artifact.
[^doublemap]: [CoreCLR Unix double-mapping implementation](https://github.com/dotnet/runtime/blob/main/src/coreclr/minipal/Unix/doublemapping.cpp). Recheck the pinned runtime revision, not only `main`.
