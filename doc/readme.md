# Melody User Guide

Melody is an experimental C#/.NET OS on Linux. `XenoAtom.Melody` is its project/library name.

## Documentation

- [01 — Architecture & V1 Design](01-design/readme.md): Implemented V1 architecture, prebuilt Alpine Linux `v3.25` kernel substrate, offline self-hosting, Linux UAPI (`XenoAtom.Melody.Linux` + `XenoAtom.Melody.Linux.CodeGen`), capability security, graphics with DRM/KMS and Vulkan, and QEMU/MCP tooling.
- [02 — Writing a Service in C#](02-services/01-writing-a-service.md): Contract, service and test of a small clock in ten minutes, then the rules of a service, its permissions, errors and versions.
- [02 — How Services Run](02-services/02-service-manager.md): What an image contains and grants, when a service starts, what happens after a failure, and how to find out why a service does not run.
- [02 — Network and Time](02-services/03-network-and-time.md): What `melody.network` and `melody.time` do in each situation, which answers of the network they believe, and their settings.
- [02 — Developing From the PC](02-services/04-from-the-pc.md): Run a service on a machine seconds after its build, replace System, and find out what happens there: with the command `melody`, from an agent, or from C#.
- [02 — Packages and Updates](02-services/05-packages-and-updates.md): What a package of a service contains, whom an image trusts, which rights a person accepts, how the installed packages go through a power cut, and how a new image gets onto a machine.
- [02 — Display and Input](02-services/06-display-and-input.md): How the pictures of the apps come to the screen, and what an app cannot do to the others.
- [02 — Hot Reload and Profilers](02-services/07-hot-reload-and-profilers.md): Which service lets a profiler or `dotnet watch` in, and how to use them.
- [02 — Settings](02-services/09-settings.md): Change a setting so that a mistake goes back by itself, where each value comes from, who may change it, and what the machine does in the rescue mode.
- [02 — All Settings](02-services/10-all-settings.md): Each setting of System and of the services in the image, with its possible values, its default and the risk of its group. The builder writes this page.
- [02 — Melody on a Real Machine](02-services/08-real-machine.md): What to prepare, the first start from a USB stick with a picture of each screen, what to do when something fails, and the machines that have run it.
