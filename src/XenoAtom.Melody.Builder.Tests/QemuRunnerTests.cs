// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.IO;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>
/// A run that is interrupted leaves its QEMU process behind. The next one ends it, and no other process.
/// </summary>
[TestClass]
public sealed class QemuRunnerTests
{
    [TestMethod]
    public void StopLeftover_EndsTheProcessOfAnInterruptedRunner() => WithRunner((root, runner, process) =>
    {
        // The directory that a runner leaves when its own process is killed: the lock is free, the number of QEMU is there.
        var interrupted = Path.Combine(root, "interrupted");
        Directory.CreateDirectory(interrupted);
        File.Copy(ProcessIdFile(runner), Path.Combine(interrupted, "qemu.pid"));

        Assert.IsTrue(QemuRunner.StopLeftover(interrupted));

        Assert.IsTrue(process.WaitForExit(5000));
        Assert.IsFalse(File.Exists(Path.Combine(interrupted, "qemu.pid")));
        Assert.IsTrue(QemuRunner.StopLeftover(interrupted), "Nothing is left.");
    });

    [TestMethod]
    public void StopLeftover_KeepsAVmThatHasARunner() => WithRunner((_, runner, process) =>
    {
        Assert.IsFalse(QemuRunner.StopLeftover(runner.Plan.VmStateDirectory));
        Assert.IsFalse(process.HasExited);
        Assert.IsTrue(File.Exists(ProcessIdFile(runner)));
    });

    [TestMethod]
    public void StopLeftover_KeepsAProcessThatStartedAtAnotherTime() => WithRunner((root, _, process) =>
    {
        File.WriteAllText(Path.Combine(root, "qemu.pid"), FormatProcessId(process, TimeSpan.FromMinutes(-1)));

        Assert.IsTrue(QemuRunner.StopLeftover(root), "Nothing is left.");
        Assert.IsFalse(process.HasExited);
    });

    [TestMethod]
    public void StopLeftover_KeepsAProcessThatIsNotQemu() => AuditRegressionTests.WithDirectory(root =>
    {
        using var self = Process.GetCurrentProcess();
        File.WriteAllText(Path.Combine(root, "qemu.pid"), FormatProcessId(self, TimeSpan.Zero));
        Assert.IsTrue(QemuRunner.StopLeftover(root));

        File.WriteAllText(Path.Combine(root, "qemu.pid"), "not a number");
        Assert.IsTrue(QemuRunner.StopLeftover(root));
    });

    [TestMethod]
    public void Dispose_EndsQemuAndItsProcessIdFile() => WithRunner((_, runner, process) =>
    {
        StringAssert.StartsWith(File.ReadAllText(ProcessIdFile(runner)), $"{process.Id} ");

        runner.Dispose();

        Assert.IsTrue(process.HasExited);
        Assert.IsFalse(File.Exists(ProcessIdFile(runner)));
    });

    private static string ProcessIdFile(QemuRunner runner) => Path.Combine(runner.Plan.VmStateDirectory, "qemu.pid");

    private static string FormatProcessId(Process process, TimeSpan offset)
        => string.Create(CultureInfo.InvariantCulture, $"{process.Id} {(process.StartTime.ToUniversalTime() + offset).Ticks}");

    // Starts a real QEMU without a machine.
    private static void WithRunner(Action<string, QemuRunner, Process> action)
    {
        var qemu = QemuProfileBuilder.FindQemuExecutable(TargetArchitecture.X64);
        if (qemu is null)
        {
            Assert.Inconclusive("QEMU is not installed.");
            return;
        }

        AuditRegressionTests.WithDirectory(root =>
        {
            var directory = Path.Combine(root, "vm");
            var plan = new QemuLaunchPlan(qemu, ["-M", "none", "-display", "none", "-nodefaults", "-no-user-config"], "tcg", directory,
                Path.Combine(directory, "qmp.sock"), Path.Combine(directory, "serial.sock"), null, Path.Combine(directory, "serial.log"));
            using var runner = new QemuRunner(plan);
            runner.Start();
            using var process = Process.GetProcessById(runner.ProcessId!.Value);
            _ = process.SafeHandle; // Keeps the exit state readable after the runner released its own handle.
            action(root, runner, process);
        });
    }
}
