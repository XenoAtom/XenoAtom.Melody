// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A result that is not read would be a failure that nobody sees.
/// </summary>
[TestClass]
public sealed class LinuxTestReportTests
{
    private const string Console = """
        [    0.812345] Run /init as init process
        melody-tests: A.Tests start
        VSTest version 18.0.0 (x64)

          Passed First [12 ms]
          Passed Row ("a [b]",1) [< 1 ms]
          Skipped Third [2 ms]
          Error Message:
           Assert.Inconclusive. Requires Linux 7.1.
          Failed Fourth [1 s]
          Error Message:
           Expected 1.
          Stack Trace:
             at Fourth()

        Total tests: 4
             Passed: 2
        melody-tests: A.Tests exit=1
        melody-tests: B.Tests start
          Passed Only [1 ms]
        The active test run was aborted.
        melody-tests: B.Tests exit=1
        melody-tests: C.Tests start
          Passed Only [1 ms]

        """;

    [TestMethod]
    public void Read_ReturnsAllResultsOfOneProject()
    {
        var report = LinuxTestReport.Read(Console.ReplaceLineEndings("\n"), "A.Tests");

        Assert.IsTrue(report.IsComplete);
        Assert.AreEqual(1, report.ExitCode);
        CollectionAssert.AreEqual(new[] { "Passed First", "Passed Row (\"a [b]\",1)", "Skipped Third", "Failed Fourth" }, report.Results.Select(static result => $"{result.Outcome} {result.Name}").ToArray());
        Assert.Contains("Requires Linux 7.1.", report.Results[2].Details);
        Assert.DoesNotContain("Expected 1.", report.Results[2].Details);
        Assert.Contains("at Fourth()", report.Results[3].Details);
    }

    [TestMethod]
    [DataRow("B.Tests", DisplayName = "Aborted")]
    [DataRow("C.Tests", DisplayName = "Not ended")]
    [DataRow("D.Tests", DisplayName = "Not started")]
    public void Read_OfAnInterruptedProjectIsNotComplete(string project)
        => Assert.IsFalse(LinuxTestReport.Read(Console.ReplaceLineEndings("\n"), project).IsComplete);
}
