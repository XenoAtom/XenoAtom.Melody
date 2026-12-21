# XenoAtom.Linux.CodeGen

Spec-driven Linux kernel syscall and UAPI code generator and drift verifier for `XenoAtom.Linux` and the freestanding native shim (`src/native/xenoatom_linux`).

## Pinned Specifications (`src/XenoAtom.Linux.CodeGen/Specs/`)

All syscall numbers and UAPI metadata are anchored to pinned Linux **7.3** (`v7.3`, matching Alpine `v3.25` `linux-lts 7.3.x`) kernel specifications:

| File | Authoritative Linux Source | Active ABI Filters |
| :--- | :--- | :--- |
| `syscall_64.tbl` | `arch/x86/entry/syscalls/syscall_64.tbl` (`v7.3`) | `common`, `64` (excludes `x32`) |
| `syscall_generic.tbl` | `scripts/syscall.tbl` (`v7.3`, symlinked by `arch/arm64/tools/syscall_64.tbl`) | `common`, `64`, `renameat`, `rlimit`, `memfd_secret` (matches `arch/arm64/kernel/Makefile.syscalls`; excludes `32`, `time32`, `stat64`, and non-arm64 arch ABIs) |
| `uapi-spec.json` | Curated UAPI spec (`schemaVersion: 1`) | Managed syscalls, native shim syscalls, per-arch `O_*` flags, verified `_IOC` ioctls, and `x86_64`/`aarch64` struct sizes/alignments |

## CLI Usage

Build and run from the repository root:

```sh
# 1. Verify zero syscall-number drift across C# and freestanding C headers
dotnet run --project src/XenoAtom.Linux.CodeGen -c Release -- \
    verify --specs src/XenoAtom.Linux.CodeGen/Specs --repo .

# 2. Emit deterministic C# bindings, C headers, and SHA-256 summary
dotnet run --project src/XenoAtom.Linux.CodeGen -c Release -- \
    generate --specs src/XenoAtom.Linux.CodeGen/Specs --out out/uapi-gen

# 3. Export the full merged x86_64 + aarch64 syscall table as normalized JSON
dotnet run --project src/XenoAtom.Linux.CodeGen -c Release -- \
    export-json --specs src/XenoAtom.Linux.CodeGen/Specs --out out/syscalls-7.3.json
```

### Generated Outputs (`generate`)

- `SyscallNumbers.g.cs` — XML-documented `LinuxSyscallId`, `SyscallNumbers.X64`, `SyscallNumbers.Arm64`, and `LinuxArchitecture` dispatchers.
- `arch_x86_64.g.h` — Freestanding `x86_64` `XL_SYS_*` macros and `syscall` inline assembly trampolines.
- `arch_aarch64.g.h` — Freestanding `aarch64` `XL_SYS_*` macros and `svc #0` inline assembly trampolines.
- `uapi-summary.json` — Kernel provenance, entry counts, and deterministic SHA-256 digests of the emitted artifacts.

All generated files use UTF-8 (no BOM) and LF (`\n`) line endings for byte-for-byte reproducibility across Windows and Linux hosts.
The summary hashes the same normalized bytes written to disk, including the final newline.

## Validation and Verification Boundaries

- The spec requires both supported architectures, their exact ABI sets and C# architecture symbols, and non-null metadata collections. Duplicate/unknown JSON properties, missing required values, non-local table filenames, unusable C# identifiers, inconsistent architecture metadata, invalid struct sizes/offsets and mismatched ioctl payload sizes are errors. Optional `fieldOffsets` may be omitted, but cannot be explicitly null.
- `syscallTable` is a portable `.tbl` basename with an identifier stem, not a path. Spec directories and the files inside them are trusted local inputs; this is not a filesystem sandbox.
- Table parsing validates all rows, including excluded ABIs. Numbers and names must be unique within each ABI and across the selected ABIs; the same number or name may legitimately occur in different, mutually exclusive ABIs.
- `verify` checks syscall constants, enum order, both architecture dispatchers and their complete switch mappings. It accepts whitespace/comments, decimal/hex/binary C# integer literals, and expression-bodied or block-bodied switches. C macros also accept octal literals, integer suffixes, parentheses and continued lines.
- The verifier is deliberately a bounded source reader, not a compiler or C preprocessor. Malformed or unsupported declarations/expressions and conditional syscall definitions are reported as drift, rather than silently skipped. Keep the existing declaration structure and native header guard with its `stdint.h` include; compile the generated sources as well. The native check compares syscall macros, not assembly semantics.
- Open flags, ioctl values and layout metadata are validated for internal consistency, not extracted from the host at each `verify` run. Kernel version upgrades still require an independent header/layout comparison.
- Serialization uses source-generated `System.Text.Json` metadata, with reflection-based serialization disabled in the CLI.

Build and test the isolated tooling projects without changing the solution:

```sh
dotnet build src/XenoAtom.Linux.CodeGen -c Release -warnaserror
dotnet build src/XenoAtom.Linux.CodeGen.Tests -c Release -warnaserror
dotnet test src/XenoAtom.Linux.CodeGen.Tests -c Release
```

Tests compile generated C# as a replacement for the existing bindings against all `XenoAtom.Linux` sources, with XML documentation and warnings-as-errors, and execute both architecture mappings. They also compare every emitted native assembly helper and signal-action layout with the existing headers.

## Upgrading the Pinned Linux Kernel Baseline

When bumping the pinned kernel specs beyond Linux 7.3:

1. **Refresh `.tbl` files:** Download `arch/x86/entry/syscalls/syscall_64.tbl` and `scripts/syscall.tbl` from the target Linux git tag into `src/XenoAtom.Linux.CodeGen/Specs/syscall_64.tbl` and `src/XenoAtom.Linux.CodeGen/Specs/syscall_generic.tbl`. Check `arch/arm64/kernel/Makefile.syscalls` for any changes to `syscall_abis_64`.
2. **Refresh `uapi-spec.json` layouts and constants via `CppAst.NET`:** Run `CppAst.NET` (backed by libclang) twice against the target kernel's exported UAPI headers (`make headers_install ARCH=x86` and `ARCH=arm64`) using `--target=x86_64-linux-gnu` and `--target=aarch64-linux-gnu` to re-extract struct sizes, alignments, field offsets, `_IOC` request numbers, and architecture-specific `O_*` flags (such as `O_DIRECTORY`, `O_NOFOLLOW`, `O_DIRECT`, and `O_LARGEFILE`). Socket ABI declarations are an exception: `struct user_msghdr`, `struct cmsghdr` and `struct ucred` are in `include/linux/socket.h`, not its exported UAPI counterpart. Extract those declarations separately; the kernel-internal `struct msghdr` is not the userspace syscall layout.
3. **Update `provenance`:** Bump `kernelVersion`, `kernelTag`, and upstream source URLs in `src/XenoAtom.Linux.CodeGen/Specs/uapi-spec.json`.
4. **Regenerate and verify:** Run `generate` and `verify`, then run the full `XenoAtom.Linux.CodeGen.Tests` and `XenoAtom.Linux.Tests` suites.
