// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary><c>melody setup</c>, the only command that erases a disk.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed class SetupCommandTests
{
    private const string Samsung = "Samsung SSD 990 PRO 1TB";

    private static readonly DiskInfo s_disk = new("/dev/nvme0n1", Samsung, 1_000_204_886_016, false, false, DiskContent.Other) { Id = "id-1" };
    private static readonly DiskInfo s_stick = new("/dev/sda", "SanDisk Ultra", 31_000_000_000, false, true, DiskContent.Melody) { Id = "id-2", HasSystemPartitions = true };

    [TestMethod]
    [DataRow("n", false)]
    [DataRow("y", true)]
    public async Task ADisk_IsErasedAndGetsTheSystem_AfterItsNameWasTyped(string restart, bool restarts)
    {
        await using ToolHome home = await StartAsync(s_disk, s_stick);
        if (restarts) home.Services.LosesAnswer = home.Machine.RestartAsync;
        (int exitCode, string output, string error) = await SetupAsync("1", Samsung, restart);

        Assert.StartsWith("""
               DISK                     SIZE
            1  Samsung SSD 990 PRO 1TB  1000 GB  contains other data
            2  SanDisk Ultra            31 GB    started from here
            Disk: Everything on "Samsung SSD 990 PRO 1TB" will be lost.
            Type this name to go on:   partitioning
              formatting
              checking
            """.ReplaceLineEndings("\n"), error);
        Assert.Contains("\nRemove the stick as soon as the machine starts again, and not before.\nStart test-vm again now? [y/N]\n", error);
        Assert.StartsWith("Done: ", output);
        Assert.AreEqual(("/dev/nvme0n1", new PrepareOptions(EraseExisting: true) { WithSystem = true, Id = "id-1" }), home.Storage.Prepared.Single());
        Assert.AreSequenceEqual(["install the system on /dev/nvme0n1"], home.Update.Calls);
        Assert.AreEqual(restarts, home.Services.Calls.Contains("reboot"), string.Join(", ", home.Services.Calls));
        Assert.AreEqual(0, exitCode, error);
    }

    /// <summary>Without a person at a terminal, the command ends before it even connects.</summary>
    [TestMethod]
    [DataRow(false, "")]
    [DataRow(true, "--json")]
    [DataRow(false, "--force")]
    public async Task AScript_ErasesNothing(bool isTerminal, string option)
    {
        await using ToolHome home = await StartAsync(s_disk, s_stick);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["setup", .. option.Length == 0 ? (string[])[] : [option]], $"1\n{Samsung}\ny\n", isTerminal);
        Assert.AreEqual(1, exitCode);
        Assert.IsEmpty(output);
        Assert.Contains("it asks a person, and nobody can answer here", error);
        AssertNothingChanged(home);
    }

    [TestMethod]
    [DataRow("1", "samsung ssd 990 pro 1tb", "Nothing was changed.")]
    [DataRow("1", "Samsung SSD 990 PRO 1TB ", "Nothing was changed.")]
    [DataRow("1", "Samsung", "Nothing was changed.")]
    [DataRow("1", "SanDisk Ultra", "Nothing was changed.")]
    [DataRow("1", "y", "Nothing was changed.")]
    [DataRow("1", "", "Nothing was changed.")]
    [DataRow("", Samsung, "Nothing was changed.")]
    [DataRow("0", Samsung, "There is no disk '0' in the list.")]
    [DataRow("4", Samsung, "There is no disk '4' in the list.")]
    [DataRow("-1", Samsung, "There is no disk '-1' in the list.")]
    [DataRow(Samsung, Samsung, "There is no disk 'Samsung SSD 990 PRO 1TB' in the list.")]
    [DataRow("2", "SanDisk Ultra", "test-vm was started from \"SanDisk Ultra\", so this disk stays as it is.")]
    [DataRow("3", "Old", "Nothing can be written to \"Old\".")]
    public async Task AnythingElseThanTheName_ChangesNothing(string disk, string name, string expected)
    {
        await using ToolHome home = await StartAsync(s_disk, s_stick, s_disk with { Path = "/dev/sdb", Model = "Old", IsReadOnly = true, Id = "id-3" });
        (int exitCode, _, string error) = await SetupAsync(disk, name, "y");
        Assert.AreEqual(1, exitCode);
        Assert.Contains(expected, error);
        AssertNothingChanged(home);
    }

    [TestMethod]
    public async Task TheEndOfTheInput_ChangesNothing()
    {
        await using ToolHome home = await StartAsync(s_disk, s_stick);
        Assert.AreEqual(1, (await ToolHome.RunAsync(["setup"], "", isTerminal: true)).ExitCode);
        Assert.AreEqual(1, (await ToolHome.RunAsync(["setup"], "1\n", isTerminal: true)).ExitCode);
        AssertNothingChanged(home);
    }

    /// <summary>A stick that is plugged in while the person types can take the path of the disk.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ADiskThatIsNotTheChosenOneAnymore_StaysAsItIs(bool isPrepared)
    {
        DiskInfo chosen = s_disk with { Path = "/dev/sdb", HasSystemPartitions = isPrepared };
        await using ToolHome home = await StartAsync(chosen, s_stick);
        DiskInfo[] later = [s_disk with { Path = "/dev/sdb", Id = "id-9", HasSystemPartitions = isPrepared }, chosen with { Path = "/dev/sdc" }, s_stick];
        home.Storage.BeforePreparation = () => home.Storage.Disks = later;
        (int exitCode, _, string error) = isPrepared
            ? await RunAndChangeAsync(() => home.Storage.Disks = later)
            : await SetupAsync("1", Samsung, "y");
        Assert.AreEqual(1, exitCode);
        Assert.Contains("is not the disk anymore that", error);
        Assert.Contains("Nothing was changed. 'melody setup' shows the disks of now.", error);
        AssertNothingChanged(home);

        static async Task<(int, string, string)> RunAndChangeAsync(Action change)
        {
            using StringWriter output = new(), error = new();
            return (await MelodyTool.RunAsync(["setup"], output, error, CancellationToken.None, new ChangingReader($"1\n{Samsung}\ny\n", change), isTerminal: true), output.ToString(), error.ToString());
        }
    }

    [TestMethod]
    public async Task DisksWithTheSameName_HaveTheirPathInIt()
    {
        DiskInfo first = s_disk, second = s_disk with { Path = "/dev/nvme1n1", Id = "id-3" };
        await using ToolHome home = await StartAsync(first, second, s_stick);
        (int exitCode, _, string error) = await SetupAsync("2", Samsung, "n");
        Assert.AreEqual(1, exitCode);
        Assert.Contains($"Everything on \"{Samsung} nvme1n1\" will be lost.", error);
        AssertNothingChanged(home);
        Assert.AreEqual(1, (await SetupAsync("2", $"{Samsung} nvme0n1", "n")).ExitCode);
        AssertNothingChanged(home);
        Assert.AreEqual(0, (await SetupAsync("2", $"{Samsung} nvme1n1", "n")).ExitCode);
        Assert.AreEqual("/dev/nvme1n1", home.Storage.Prepared.Single().Disk);
    }

    [TestMethod]
    public async Task DisksWithTheSameName_HaveTheirSerialNumberInIt_WhenTheyTellIt()
    {
        DiskInfo first = s_disk with { Serial = "S6Z1NJ0W1" }, second = first with { Path = "/dev/nvme1n1", Id = "id-3", Serial = "S6Z1NJ0W2" };
        Assert.AreSequenceEqual([$"{Samsung} S6Z1NJ0W1", $"{Samsung} S6Z1NJ0W2", "SanDisk Ultra"], SetupCommand.GetNames([first, second, s_stick with { Serial = "4C5300" }]));
        foreach (string? serial in (string?[])[null, "", first.Serial, "s6z1nj0w1", "S6Z1\u001b[2J"])
            Assert.AreSequenceEqual([$"{Samsung} nvme0n1", $"{Samsung} nvme1n1"], SetupCommand.GetNames([first, second with { Serial = serial }]), serial);

        await using ToolHome home = await StartAsync(first, second, s_stick);
        (int exitCode, _, string error) = await SetupAsync("2", $"{Samsung} S6Z1NJ0W2", "n");
        Assert.AreEqual(0, exitCode, error);
        Assert.AreEqual("/dev/nvme1n1", home.Storage.Prepared.Single().Disk);
    }

    [TestMethod]
    public void ANameThatADiskGivesItself_CanBeTyped_AndIsNeverThatOfAnother()
    {
        AssertNames([("/dev/sda", " Disk\u001b[2J  \u202eOne\n")], ["Disk One"]);
        AssertNames([("/dev/sda", ""), ("/dev/sdb", " ")], ["sda", "sdb"]);
        AssertNames([("/dev/sda", "Disk"), ("/dev/sdb", "disk")], ["Disk sda", "disk sdb"]);
        AssertNames([("/dev/sda", "Disk"), ("/dev/sdb", "Disk"), ("/dev/sdc", "Disk sda")], ["/dev/sda", "/dev/sdb", "/dev/sdc"]);

        static void AssertNames((string Path, string Model)[] disks, string[] expected) =>
            Assert.AreSequenceEqual(expected, SetupCommand.GetNames([.. disks.Select(static disk => s_disk with { Path = disk.Path, Model = disk.Model })]));
    }

    [TestMethod]
    public async Task AnInterruptedInstallation_GoesOnWithoutErasingAgain()
    {
        await using ToolHome home = await StartAsync(s_disk with { HasSystemPartitions = true, Content = DiskContent.Melody }, s_stick);
        (int exitCode, _, string error) = await SetupAsync("1", Samsung, "n");
        Assert.AreEqual(0, exitCode, error);
        Assert.Contains("prepared for Melody", error);
        Assert.IsEmpty(home.Storage.Prepared);
        Assert.HasCount(1, home.Update.Calls);
    }

    [TestMethod]
    public async Task AWarningAndAnError_ReachThePerson()
    {
        await using ToolHome home = await StartAsync(s_disk, s_stick);
        home.Update.Watch = static (operation, _) => new[] { FakeUpdate.Create(operation, DeploymentResult.Done, UpdateSteps.Done) with { Warning = "The firmware has not taken the entry." } }.ToAsyncEnumerable();
        (int exitCode, string output, _) = await SetupAsync("1", Samsung, "n");
        Assert.AreEqual(0, exitCode);
        Assert.EndsWith("\nWarning: The firmware has not taken the entry.", output);

        // Without a system on the disk, nobody is asked to start the machine again.
        home.Update.Watch = static (operation, _) => new[] { FakeUpdate.Create(operation, DeploymentResult.Undone, UpdateSteps.Done) with { Error = "The kernel is damaged." } }.ToAsyncEnumerable();
        (exitCode, output, string error) = await SetupAsync("1", Samsung, "y");
        Assert.AreEqual(1, exitCode);
        Assert.EndsWith("The kernel is damaged.", output);
        Assert.DoesNotContain("[y/N]", error);

        int installations = home.Update.Calls.Count;
        home.Storage.Failure = new JsonRpcException(StorageErrorCodes.PreparationFailed, "mke2fs has failed.");
        (exitCode, _, error) = await SetupAsync("1", Samsung, "y");
        Assert.AreEqual(1, exitCode);
        Assert.EndsWith("mke2fs has failed.\nThe disk does not start. Run 'melody setup' again.", error);
        Assert.HasCount(installations, home.Update.Calls);
        Assert.IsEmpty(home.Services.Calls);
    }

    [TestMethod]
    public async Task AMachineWithoutAnotherDisk_SaysSo()
    {
        await using ToolHome home = await StartAsync(s_stick);
        (int exitCode, _, string error) = await SetupAsync("1", "SanDisk Ultra", "y");
        Assert.AreEqual(1, exitCode);
        Assert.Contains("test-vm has no other disk on which the system can be installed.", error);
        AssertNothingChanged(home);
    }

    /// <summary>Neither the command nor the tool of an agent that calls any method is another way to erase a disk.</summary>
    [TestMethod]
    [DataRow("melody.storage/prepareDisk")]
    [DataRow("melody.storage.v1/PrepareDisk")]
    [DataRow("melody.update/installToDisk")]
    public async Task ACallByItsName_ErasesNothing(string method)
    {
        const string Parameters = """{ "disk": "/dev/nvme0n1", "options": { "eraseExisting": true, "withSystem": true, "id": "id-1" } }""";
        await using ToolHome home = await StartAsync(s_disk, s_stick);
        (int exitCode, _, string error) = await ToolHome.RunAsync(["call", method, Parameters], "", isTerminal: true);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("Only a person can erase a disk", error);
        await using MelodyMcpTests.Agent agent = await MelodyMcpTests.Agent.StartAsync();
        JsonElement answer = await agent.CallAsync("contract_call", new() { ["method"] = method, ["parameters"] = Parameters }, isError: true);
        Assert.Contains("Only a person can erase a disk", answer.GetProperty("error").GetString()!);
        Assert.Contains("'melody setup --device test-vm' at a terminal", answer.GetProperty("nextStep").GetString()!);
        AssertNothingChanged(home);
    }

    private static async Task<ToolHome> StartAsync(params DiskInfo[] disks)
    {
        ToolHome home = await ToolHome.StartAsync();
        home.Storage.Disks = disks;
        return home;
    }

    private static Task<(int ExitCode, string Output, string Error)> SetupAsync(string disk, string name, string restart) => ToolHome.RunAsync(["setup"], $"{disk}\n{name}\n{restart}\n", isTerminal: true);

    private static void AssertNothingChanged(ToolHome home)
    {
        Assert.IsEmpty(home.Storage.Prepared);
        Assert.IsEmpty(home.Update.Calls);
        Assert.IsEmpty(home.Services.Calls);
    }

    /// <summary>Changes something as soon as the second line, the name, was read.</summary>
    private sealed class ChangingReader(string text, Action change) : StringReader(text)
    {
        private int _lines;

        public override string? ReadLine()
        {
            string? line = base.ReadLine();
            if (++_lines == 2) change();
            return line;
        }
    }
}
