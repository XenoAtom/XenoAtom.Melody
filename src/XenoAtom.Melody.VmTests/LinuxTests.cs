// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.RegularExpressions;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The tests that need Linux, root and a new kernel. No development computer has all of it.
/// </summary>
[TestClass]
public sealed partial class LinuxTests : VmTest
{
    // Why a test may be inconclusive here. The machine has everything else, so another reason is a mistake in the test or in the image.
    private static readonly string[] AcceptedReasons =
    [
        "This kernel has CLONE_PIDFD_AUTOKILL.",
        "Needs a PS/2 keyboard, which an Arm machine does not have.",
        "This machine has a UEFI firmware, and its boot menu stays as it is.",
        "Needs an ordinary user: the kernel refuses nothing to root.",
    ];

    [TestMethod]
    public async Task Linux_tests_pass_on_the_kernel_of_Melody()
    {
        var image = await LinuxTestImage.BuildAsync(TestContext.CancellationToken);

        // The names of some tests contain the text of a panic, so a real one is recognized here.
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.DirectWithVariables, Image = image, MemoryMiB = 4096, CpuCount = 4, KernelArguments = ["panic=-1", "i2c-i801.disable_features=0x10"], ExpectPanic = true, IsLongTest = true });
        var end = await vm.Console.WaitForAsync(EndOfTests(), TimeSpan.FromMinutes(5));
        Assert.AreEqual(LinuxTestImage.EndMarker, end.Value, vm.Console.LastLines());

        // The kernel ignores a parameter that it does not know, without a message.
        Assert.Contains("melody-tests: stop_on_reboot=0\n", vm.Console.Text);
        Assert.Contains("melody-tests: sig_enforce=Y\n", vm.Console.Text);

        var problems = new StringBuilder();
        foreach (var project in LinuxTestImage.Projects)
        {
            var report = LinuxTestReport.Read(vm.Console.Text, project);
            TestContext.WriteLine($"{project}: exit={report.ExitCode}, passed={report.Count("Passed")}, failed={report.Count("Failed")}, skipped={report.Count("Skipped")}");

            foreach (var result in report.Results)
            {
                if (result.Outcome == "Failed" || (result.Outcome == "Skipped" && !AcceptedReasons.Any(reason => result.Details.Contains(reason, StringComparison.Ordinal))))
                    problems.AppendLine($"{project}: {result.Outcome} {result.Name}").AppendLine(result.Details);
            }

            if (!report.IsComplete)
                problems.AppendLine($"{project}: the run is not complete (exit code {report.ExitCode}, {report.Results.Count} results).").AppendLine(report.Text[^Math.Min(report.Text.Length, 4000)..]);
        }

        if (problems.Length > 0) Assert.Fail(problems.ToString());
    }

    [GeneratedRegex(@"^" + LinuxTestImage.EndMarker + @"|\[ *\d+\.\d+\] Kernel panic", RegexOptions.Multiline)]
    private static partial Regex EndOfTests();
}
