// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The commands for the two copies of the system.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed class ImageCommandTests
{
    [TestMethod]
    [Timeout(20_000)]
    public async Task AnUpdate_ShowsItsParts_AndBothCopies()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Update.System = FakeUpdate.FirstImage;
        string folder = FakeUpdate.CreateImage(home.Machine.Folder);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["update", folder]);
        Assert.AreEqual(0, exitCode, error);
        Assert.AreEqual("  sending\n  checking\n  writing 50 %\n  verifying\n  restarting 100 %\n  confirming", error);
        Assert.MatchesRegex(@"^COPY +STATE +VERSION +GENERATION\nA +default +0\.1\.0 +os-1\nB +runs +0\.2\.0 +os-2\nThe copy B is on trial since \S.*\. It becomes the default when everything has worked for a while", output);
        Assert.MatchesRegex(@"\nPART +SECONDS\nsend 3 of 3 files +\d+\.\d\ncheck and write +\d+\.\d\nverify +\d+\.\d\nrestart until it answers +\d+\.\d\nconfirm +\d+\.\d\ntotal +\d+\.\d$", output);
        await home.Update.Restarted;

        (exitCode, output, _) = await ToolHome.RunAsync(["rollback", "--json"]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual("A", JsonElement.Parse(output).GetProperty("running").GetString());
        await home.Update.Restarted;

        home.Update.AfterRestart = static system => system with { LastTrial = system.LastTrial! with { HasFailed = true } };
        (exitCode, output, error) = await ToolHome.RunAsync(["update", folder]);
        Assert.AreEqual(1, exitCode);
        Assert.IsEmpty(output);
        Assert.Contains("The copy B does not work", error);
        (exitCode, _, error) = await ToolHome.RunAsync(["update", home.Machine.FrameworkFolder]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("has no image.json", error);
    }

    [TestMethod]
    public async Task TheStatus_ShowsTheCopies()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["status"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"test-vm +Machine +Online", output);
        Assert.Contains("melody services why test.bad --device test-vm", output);
        Assert.EndsWith("\n\nThe copies of its system are not known: The machine was not started from a disk with two copies of the system.", output);

        home.Update.System = FakeUpdate.FirstImage;
        (_, output, _) = await ToolHome.RunAsync(["status"]);
        Assert.MatchesRegex(@"\n\nCOPY +STATE +VERSION +GENERATION\nA +runs, default +0\.1\.0 +os-1\nB +cannot start$", output);
        var trial = new SystemVersionTrial("B", "os-2", DateTimeOffset.UtcNow, HasFailed: true, WaitsForPc: false);
        home.Update.System = FakeUpdate.FirstImage with { LastTrial = trial };
        (_, output, _) = await ToolHome.RunAsync(["status"]);
        Assert.MatchesRegex(@"\nThe copy B has failed its trial of \S.*, so the machine has gone back to the other one\.$", output);
        home.Update.System = FakeUpdate.FirstImage with { Running = "B", LastTrial = trial with { HasFailed = false, WaitsForPc = true } };
        (_, output, _) = await ToolHome.RunAsync(["status"]);
        Assert.Contains("and waits for the PC.", output);
        (_, output, _) = await ToolHome.RunAsync(["status", "--json"]);
        Assert.AreEqual("B", JsonElement.Parse(output).GetProperty("system").GetProperty("running").GetString());
        (_, output, _) = await ToolHome.RunAsync(["devices", "--json"]);
        Assert.IsFalse(JsonElement.Parse(output)[0].TryGetProperty("system", out _));
    }
}
