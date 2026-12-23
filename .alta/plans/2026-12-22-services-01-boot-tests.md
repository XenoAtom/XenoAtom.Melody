---
title: "Services 1: boot tests that start Melody in QEMU and check it"
status: done
created: 2026-12-22
summary: One command builds an image, starts it in QEMU and checks a boot, a power cut, a crash and a rollback. The tests that need Linux and root run on Melody's own kernel too. Nothing does this today, and the next plans change exactly these parts.
---

# Services 1: boot tests that start Melody in QEMU and check it

Many unit tests check the parts of Melody, and none starts the whole system. The next plans change PID 1 and System, where a mistake shows only in a boot. After this plan, `dotnet test` also starts the real image in QEMU, and a later plan proves its result with a few lines of C#.

Read the [overview](2026-12-22-services-00-overview.md) first. This plan needs no other one.

## What changes

### A virtual machine as a C# object

A new project, `src/XenoAtom.Melody.VmTests`, contains the class `MelodyVm` and the tests that use it:

```csharp
[TestMethod] // In a class that derives from VmTest
public async Task Keeps_its_logs_after_a_power_cut()
{
    using VmDisk disk = VmDisk.CreateBlank();
    await using (MelodyVm vm = await MelodyVm.StartAsync(new() { Disk = disk }))
    {
        await vm.Console.WaitForAsync("Confirmed active generation");
        await Task.Delay(TimeSpan.FromSeconds(15)); // The log service flushes at most every 10 seconds
    } // Ends QEMU at once, like a power cut

    await using MelodyVm again = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.recovery=1"] });
    await again.Console.WaitForAsync("melody-recovery> ");
    string logs = await again.Console.RunAsync("logs -1");
    Assert.Contains("Confirmed active generation", logs);
}
```

| Type | Members | Notes |
| :--- | :--- | :--- |
| `MelodyVm` | `StartAsync(VmOptions)`, `Console`, `ResetAsync()`, `InspectAsync()`, `ScreenshotAsync()`, `DisposeAsync()` | One QEMU process. `ResetAsync` is `system_reset` of QMP, `InspectAsync` uses the development channel. |
| `VmOptions` | `Image`, `Disk`, `KernelArguments`, `MemoryMiB = 1536`, `CpuCount = 2` | Plans 7 and 9 add the network and the start with UEFI |
| `VmConsole` | `WaitForAsync(text, timeout)`, `RunAsync(command)`, `Text` | Reads the file `serial.log` that QEMU writes, because the socket loses what was sent before somebody connected. The socket is used to type. |
| `VmDisk` | `CreateBlank(sizeMiB = 256)`, `Copy()`, `Dispose()` | A raw file in the folder of the test |
| `VmImage` | `Default`, `BuildAsync(label)` | Built once for all tests |
| `VmTest` | | Base class of the tests: inconclusive without QEMU, one folder per test, and the console and the last screen in the result of a failed one |

`WaitForAsync` continues after the last match. A second wait for the same text therefore means its next occurrence, which is what a test needs after a reset. It fails at once, with the last 60 lines of the console, when

- the timeout is over (60 s, six times more when QEMU runs without hardware acceleration),
- QEMU has ended,
- the console shows `Kernel panic` before the text and the test did not ask for one (`VmOptions.ExpectPanic`).

### The tests start the VM exactly like `dev`

`MelodyDevOrchestrator.RunAsync` builds the image, prepares the VM and runs it, in one method. Its middle part becomes a method that both use, so a test never runs with other settings than the developer:

```csharp
// src/XenoAtom.Melody.Builder/Dev/MelodyDevOrchestrator.cs
internal static MelodyDevImage ResolveImage(MelodyDevOptions options);

// Returns null when this host cannot run the VM, and writes the reason to a TextWriter.
internal static Task<MelodyLaunch?> PrepareLaunchAsync(MelodyDevOptions options, MelodyDevImage image, ..., CancellationToken cancellationToken);

internal sealed record MelodyLaunch(QemuLaunchPlan Plan, QemuUefiFirmware? Firmware, bool Headless);
```

`MelodyDevOptions` gets four options:

| Option | For |
| :--- | :--- |
| `ExtraKernelArguments` | Added to the kernel command line. Also `dev --append "<arguments>"`. |
| `VmStateDirectory` | Several VMs share one image, and each needs a folder of its own. Today it is always `<out>/vm`. |
| `GenerationLabel` | Written as `label.txt` beside `XenoAtom.Melody.System.dll` before the image is packed. The id of a generation is a hash of these files, so another label gives another generation. |
| `ArtifactsDirectory` | The `--artifacts-path` of the `dotnet publish` commands that build an image. `dotnet test` builds and tests the same projects at the same time, and both would write to their `obj/`. |

`MelodyDevBuildResult` also returns the `GenerationId`. `EnsureCachedZigAsync` moves from `Program.cs` to `Native/ZigProvisioner.cs`, because the tests build images too.

### The VM gets a processor that .NET 11 was compiled for

The libraries of .NET 11 for Linux are precompiled for x86-64-v3, which includes AVX2. On an older processor the runtime ignores this code and compiles the methods again at each start. The CPU model of the QEMU profile has only AVX. With the missing features, the Linux tests below ran in 27 s instead of 34 s:

```csharp
// src/XenoAtom.Melody.Builder/Qemu/QemuProfileBuilder.cs
"whpx" => "qemu64,+ssse3,+sse4.1,+sse4.2,+popcnt,+xsave,+avx,+rdrand,+avx2,+bmi1,+bmi2,+f16c,+fma,+abm,+movbe",
```

### Two switches in the system, for tests

| On the kernel command line | Effect | Where |
| :--- | :--- | :--- |
| `melody.recovery=1` | PID 1 enters its recovery console after it mounted `/melody`, before it starts a generation. `retry` continues the boot. | `BootConfig.StartInRecovery`, `BootstrapController.RunCoreAsync` |
| `melody.test_crash=system-start[,<generation>]` | System ends with `Environment.FailFast` before it is ready, each time | `XenoAtom.Melody.System/Program.cs` |
| `melody.test_crash=system-ready[,<generation>]` | The same one second after it is ready, once per boot (it first creates `/run/melody-test-crash`) | as above |

The values `managed` and `native`, which crash PID 1, stay as they are. With a generation id, only that generation crashes. `melody.recovery=1` is useful without tests as well: it opens the console of a machine that still boots.

### The tests that need Linux run on Melody's kernel

Many tests need Linux, and 37 of them also need root and a kernel newer than 7.0: Landlock, mount namespaces, cgroups. On Windows they are inconclusive, and WSL has kernel 6.18. So nobody runs them on the PC, and the plans 2, 5 and 6 change exactly what they check.

A second, small image runs them: the same kernel, BusyBox, the .NET SDK and the test projects, all in one initramfs. Its `/init` is this script, which runs the 556 tests of six projects in 21 s:

```sh
#!/bin/sh
export PATH=/usr/dotnet:/bin:/sbin:/usr/bin
mount -t proc proc /proc; mount -t sysfs sysfs /sys; mount -t devtmpfs devtmpfs /dev
mkdir -p /dev/pts /dev/shm; mount -t devpts devpts /dev/pts; mount -t tmpfs tmpfs /dev/shm
mount -t tmpfs tmpfs /run; mount -t tmpfs tmpfs /tmp
mount -t cgroup2 cgroup2 /sys/fs/cgroup; mount -t tracefs tracefs /sys/kernel/tracing
echo "+cpu +memory +pids +io" > /sys/fs/cgroup/cgroup.subtree_control
ip link set lo up
export DOTNET_ROOT=/usr/dotnet HOME=/root DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1
export XENOATOM_MELODY_LINUX_SHIM_PATH=/tests/libxenoatom_melody_linux.so MELODY_TEST_CGROUP_ROOT=/sys/fs/cgroup
for test in /tests/*/; do
  name=$(basename "$test")
  echo "melody-tests: $name start"
  dotnet test "$test$name.dll" --logger "console;verbosity=detailed" </dev/null # Also why a test is inconclusive
  echo "melody-tests: $name exit=$?"
done
echo "melody-tests: done"
poweroff -f
```

- **The SDK can be small.** Without `Roslyn`, `FSharp`, `Sdks`, `DotnetTools`, `Containers` and the folders of languages it has 180 MB instead of 664, and still runs tests. `runtimes/` of the test projects needs only `linux-x64` and `linux-musl-x64`.
- **BusyBox** must not get into the image of Melody. It is in a group of its own in `substrate.lock.json`, `optionalPackages["linux-tests"]`, which the builder of an image does not read. `SubstrateLockManager` excludes BusyBox from all packages, except in a group that names it.
- The machine is started with `rdinit=/init panic=-1` and 4 GiB of memory. The kernel needs no module for this.
- Two tests failed in the trial. `UidMaps_AreInvariantAndRejectEmptyRanges` needs the ICU libraries, which the image now has. `PersistentUpgrade_AndRollback_PreservesPriorImmutableSharedFrameworkAndManifestIntegrity` used the shared frameworks of its host: `GenerationStore` verified them in `/usr/dotnet/shared`, and skipped that when the folder did not exist, which is the case everywhere except in this image. The test now names its own folder.
- A test that is inconclusive there is a failure, unless its reason is in a short list. Today the list has one: a test for kernels without `CLONE_PIDFD_AUTOKILL`.

### Where it runs

- The tests are part of `dotnet test`. `[TestCategory("VM")]` on the class allows `dotnet test --filter TestCategory!=VM` for a quick run.
- Without QEMU, or with `MELODY_VM_TESTS=0`, they are inconclusive, like `LiveQemuSmokeTests`. This is what happens on GitHub today.
- `MELODY_VM_IMAGE=<folder>` uses an image that exists, instead of building one.
- The build of an image may take 10 minutes. `MELODY_VM_TIMEOUT_FACTOR=<n>` multiplies this limit and those of the waits.
- `dotnet test` sets `MSBUILDENSURESTDOUTFORTASKPROCESSES=1` for its children. A new node of MSBuild then keeps the output of the `dotnet publish` that started it open, and the build of the image never ended. `NativeAotCrossBuilder.RunProcessAsync` removes the variable.
- Everything is written to `out/vm-tests/`, which git ignores. A test that fails leaves `serial.log` and a screenshot there and attaches both to its result.

**Times measured on the development PC:**

| What | Time |
| :--- | :--- |
| Build of the image, all sources new | 19 s, and 35 s more once per checkout to compile the wrapper of the linker |
| Build of the image, nothing changed | 14 s |
| Start until `Confirmed active generation`, disk with Melody | 4.2 s (4.4 s with the old CPU model) |
| Start until `Confirmed active generation`, blank disk of 256 MiB | 5.5 s (5.7 s with the old CPU model) |
| `dotnet test XenoAtom.Melody.VmTests -c Release` | 64 s |
| `dotnet test -c Release`, all projects | 65 s |

A blank disk of 1 GiB needs 5 s more, because the installer first reads all of it to prove that it is blank. That is why test disks have 256 MiB.

## Steps

- [x] 1. **Split `RunAsync`, and correct the CPU model.** Change the line above and its test in `QemuProfileBuilderTests`. Measure the boot before and after. Add `PrepareLaunchAsync`, `MelodyLaunch` and the four options with `dev --append`. Move `EnsureCachedZigAsync`. Files: `Builder/Dev/MelodyDevOrchestrator.cs`, `Builder/Program.cs`, `Builder/Native/ZigProvisioner.cs`. Tests in `Builder.Tests`: the arguments of QEMU are the same as before, extra arguments are at the end, a label changes the generation id.
- [x] 2. **Add the switches.** `BootConfig` reads both. `BootstrapController` enters the console with the reason `Asked on the kernel command line`. System reads `/proc/cmdline` with `BootConfig` and crashes when asked. Tests in `Melody.Tests` (parsing) and `Bootstrap.Tests` (recovery is entered once, `retry` boots).
- [x] 3. **Create `XenoAtom.Melody.VmTests`** with the five types above. References: `XenoAtom.Melody.Builder`, `XenoAtom.Qmp`, `XenoAtom.Qmp.McpServer` (for `MelodyGuestChannelClient`). `XenoAtom.Melody.Builder.csproj` gives it access to its internals. Settings of the project as in `XenoAtom.Qmp.Tests`. Add it to the solution.
- [x] 4. **Start and stop reliably.** Three free ports for each VM, taken as `LiveQemuSmokeTests.AllocateLoopbackPort` does, and a second attempt when a port was taken meanwhile. `QemuRunner` writes `qemu.pid` beside `.runner.lock`. The start of a test run ends QEMU processes that an interrupted run left in `out/vm-tests/`.
- [x] 5. **Write the four tests** of the next section. They run at the same time (`[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]`), and `MelodyVm.StartAsync` waits until fewer than three VMs run. `MELODY_VM_COUNT` changes this number.
- [x] 6. **Run the Linux tests in a VM.** `LinuxTestImage` in `XenoAtom.Melody.VmTests` builds the second image with `InitramfsBuilder` from the output folders of the test projects. The test `Linux_tests_pass_on_the_kernel_of_Melody` starts it, reads the lines `melody-tests:`, and fails with the messages of the failed tests. The group `linux-tests` in `SubstrateLockManager`. Explain the failing test above, then correct the test or the code.
- [x] 7. **Document it.** `doc/01-design/06-build-qemu-and-mcp.md`: a section "Boot tests" with the commands and variables. `doc/01-design/02-boot-and-self-hosting.md`: the switches, in the table of kernel parameters. `doc/01-design/03-linux-uapi.md`: the section on tests says how the Linux tests run. `readme.md` and `AGENTS.md`: one line each on how to run and skip them.

## How it is verified

| Test | What it does | What it must see |
| :--- | :--- | :--- |
| `Boots_a_blank_disk` | Starts with a blank disk | `Confirmed active generation '<id>'`, the same id from `InspectAsync`, a screenshot with more than one color |
| `Keeps_its_logs_after_a_power_cut` | As in the example | The messages of the first boot in the second one |
| `Starts_System_again_after_a_crash` | `melody.test_crash=system-ready` | `exited unexpectedly`, then a second `Confirmed active generation`. After a restart with `melody.recovery=1`, `crashes` lists the report. |
| `Linux_tests_pass_on_the_kernel_of_Melody` | Runs the test projects as root in the second image | All results of each project, no failed test, and none skipped because of missing rights or an old kernel |
| `Goes_back_when_a_new_generation_fails` | Boots image A. Then image B with the same disk and `melody.test_crash=system-start,<B>`. | Three times `exited before readiness`, then `Confirmed active generation '<A>'` |

- [x] `dotnet test -c Release` in `src` runs all tests, the VM tests included, and all pass.
- [x] `dotnet test XenoAtom.Melody.VmTests -c Release` ends within three minutes on the development PC.
- [x] The harness is honest: with `melody.test_crash=system-start` added to `Boots_a_blank_disk`, the test fails and shows the console.
- [x] Without QEMU, the tests are inconclusive and the run is green. Checked with a build that does not find QEMU, because other sessions used the installed one. The same with `MELODY_VM_TESTS=0`.
- [x] `melody-builder dev` still works as before, by hand.
- [x] After a test run was killed, its QEMU still runs. The next run ends it and no other process.
- [x] The boot tests pass in eleven complete runs in a row. The first one had a new value of `MSBUILDNODEHANDSHAKESALT`, so that the build of the image starts its own nodes.

## Parts for sub-sessions

Steps 1 and 2 touch different projects and can be built at the same time. Steps 3 to 5 belong together and need both. Step 6 needs only step 3.

## Decisions

| Decision | Choice | Why |
| :--- | :--- | :--- |
| How a test sees the system | Text on the serial console, the development channel, screenshots | They exist, and they work when half of the system does not. Plan 5 adds calls to services. |
| What a test waits for | The messages with a number of `BootEvents` | They are stable: a number is never used twice |
| End of a VM | Always a power cut | It is the hardest case, and there is no way to ask for a clean end yet (QEMU's power button does nothing in Melody today). Plan 5 adds one. |
| In `dotnet test` by default | Yes | A test that must be asked for is forgotten |

## Risks

- **A slow PC makes tests fail at random.** The tests wait for a text and not for a time. The only exception is the test of the power cut, which gives the log service 15 s for its flush. Otherwise only the timeout depends on the speed.
- **Three VMs need 4.5 GiB of memory, and the one with the Linux tests 4 GiB.** `MELODY_VM_COUNT=1` starts one at a time.

## Out of scope

- Running these tests on GitHub. It needs QEMU and KVM on the runner, and can be added later without a change here.
- Tests of the start with UEFI and of a kernel panic: plan 9, which needs them.
