# Melody User Guide

Melody is an experimental C#/.NET OS on Linux. `XenoAtom.Melody` is its project/library name.

## Documentation

- [01 — Architecture & V1 Design](01-design/readme.md): Implemented V1 architecture, prebuilt Alpine Linux `v3.25` kernel substrate, offline self-hosting, Linux UAPI (`XenoAtom.Linux` + `XenoAtom.Linux.CodeGen`), capability security, DRM/Vulkan (`Lavapipe/DRM` + qualified GBM/Vulkan), and QEMU/MCP tooling.
- [02 — Writing a Service in C#](02-services/01-writing-a-service.md): Contract, service and test of a small clock in ten minutes, then the rules of a service, its permissions, errors and versions.
- [03 — Network and Time](02-services/03-network-and-time.md): What `melody.network` and `melody.time` do in each situation, which answers of the network they believe, and their settings.
