// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What the PC sends to a machine that compiles its own system. System is a fake here: its own part has tests in <c>XenoAtom.Melody.System.Tests</c>.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class SourcesTests
{
    private readonly FakeSelfHost _selfHost = new();

    [TestMethod]
    public async Task Sources_AreSent_WithoutWhatTheMachineHas()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _selfHost);
        string folder = Directory.CreateDirectory(Path.Combine(machine.Folder, "src")).FullName;
        Directory.CreateDirectory(Path.Combine(folder, "a", "b"));
        File.WriteAllText(Path.Combine(folder, "a", "b", "System.cs"), "class System;");
        File.WriteAllText(Path.Combine(folder, "NuGet.Config"), "<configuration />");
        _selfHost.Files["old.cs"] = Create("old.cs", "deleted on the PC");

        Assert.AreEqual(2, await machine.Device.SendSourcesAsync(folder));
        Assert.AreSequenceEqual([Create("NuGet.Config", "<configuration />"), Create("a/b/System.cs", "class System;")], _selfHost.Calls.Single());
        Assert.IsEmpty(await machine.Device.Open<IDevlink>().GetMissingFilesAsync([.. _selfHost.Files.Values.Where(static file => file.Path != "old.cs").Select(static file => file.Sha256)]));

        File.WriteAllText(Path.Combine(folder, "a", "b", "System.cs"), "class System2;");
        Assert.AreEqual(1, await machine.Device.SendSourcesAsync(folder));
        Assert.AreSequenceEqual([Create("a/b/System.cs", "class System2;")], _selfHost.Calls[1]);
        Assert.AreEqual(0, await machine.Device.SendSourcesAsync(folder));
        Assert.HasCount(2, _selfHost.Calls, "A folder without changes needs no call.");
    }

    /// <summary>The machine does not list such files either, so they would go to it with each call. And a build of the PC would get in the way of the one there.</summary>
    [TestMethod]
    public async Task WhatABuildHasWritten_StaysOnThePc()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _selfHost);
        string folder = Directory.CreateDirectory(Path.Combine(machine.Folder, "src")).FullName;
        foreach (string path in (string[])["System/Program.cs", "System/bin/Release/System.dll", "System/obj/project.assets.json", ".vs/state", "System/binary/kept.cs", "obj.txt"])
        {
            string file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, path);
        }
        Assert.AreEqual(3, await machine.Device.SendSourcesAsync(folder));
        Assert.AreSequenceEqual(["System/Program.cs", "System/binary/kept.cs", "obj.txt"], _selfHost.Files.Keys);
    }

    [TestMethod]
    public async Task ManyOrLargeSources_AreSentInSeveralMessages()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _selfHost);
        string folder = Directory.CreateDirectory(Path.Combine(machine.Folder, "src")).FullName;
        // The JSON of such a name is much longer than the name.
        for (int i = 0; i < 700; i++) File.WriteAllText(Path.Combine(folder, $"Datei mit Umlauten äöüß {i}.cs"), "the same text");
        Assert.AreEqual(700, await machine.Device.SendSourcesAsync(folder));
        Assert.HasCount(700, _selfHost.Files);
        Assert.IsInRange(2, 4, _selfHost.Calls.Count);

        _selfHost.Calls.Clear();
        File.WriteAllBytes(Path.Combine(folder, "1.bin"), new byte[9 * 1024 * 1024]);
        File.WriteAllBytes(Path.Combine(folder, "2.bin"), [.. Enumerable.Repeat((byte)1, 9 * 1024 * 1024)]);
        Assert.AreEqual(2, await machine.Device.SendSourcesAsync(folder));
        Assert.HasCount(2, _selfHost.Calls);
    }

    [TestMethod]
    public async Task SourcesThatCannotBeSent_ChangeNothing()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _selfHost);
        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.SendSourcesAsync(Path.Combine(machine.Folder, "missing")));
        Assert.StartsWith("The sources in ", exception.Message);

        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 10);
        exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.SendSourcesAsync(machine.Folder));
        Assert.StartsWith("test-vm is used by an agent", exception.Message);
        Assert.IsEmpty(_selfHost.Calls);
    }

    private static DeployedFile Create(string path, string text) => new(path, Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))), text.Length);

    private sealed class FakeSelfHost : ISelfHost
    {
        internal SortedDictionary<string, DeployedFile> Files { get; } = new(StringComparer.Ordinal);

        internal List<DeployedFile[]> Calls { get; } = [];

        public async IAsyncEnumerable<DeployedFile> ListFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (DeployedFile file in Files.Values.ToArray())
            {
                await Task.Yield();
                yield return file;
            }
        }

        public Task WriteFilesAsync(DeployedFile[] files, CancellationToken cancellationToken)
        {
            Calls.Add(files);
            foreach (DeployedFile file in files) Files[file.Path] = file;
            return Task.CompletedTask;
        }

        public Task<RebuildResult> RebuildAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SdkTestResult> TestSdkAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
