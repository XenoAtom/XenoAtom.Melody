// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The files of a generation: what is written, what is deleted, and that nothing is ever half there.</summary>
[TestClass]
public sealed class DeploymentStorageTests
{
    private const string V1 = "0.1.0-g1", V2 = "0.1.0-g2";

    private readonly DeploymentFolders _folders = new();

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task Generation_IsInstalledWithItsFramework()
    {
        _folders.AddImageGeneration("image", V1);
        await InstallAsync(_folders.CreateGeneration("new", V2));
        AssertGenerations("new");
        AssertFrameworks(V2);
        Assert.IsTrue(CreateGenerations().IsGenerationDirectoryValid("new", ["XenoAtom.Melody.System.dll", "services/a/a.dll"]));
        Assert.IsTrue(File.Exists($"{_folders.Melody}/bin/gen-new/.deployed"));
        Assert.IsTrue(File.Exists($"{_folders.Melody}/shared/XenoAtom.Melody.App/{V2}/.deployed"));
        if (!OperatingSystem.IsWindows()) Assert.AreEqual("0644 0755", $"{Mode(File.GetUnixFileMode($"{_folders.Melody}/bin/gen-new/services/a/a.dll"))} {Mode(File.GetUnixFileMode($"{_folders.Melody}/bin/gen-new/services/a"))}");

        static string Mode(UnixFileMode mode) => "0" + Convert.ToString((int)mode, 8);
    }

    [TestMethod]
    public async Task WhatTheImageHas_IsNotWritten()
    {
        _folders.AddImageGeneration("image", V1);
        await InstallAsync(_folders.CreateGeneration("image", V1), running: "other");
        AssertGenerations();
        await InstallAsync(_folders.CreateGeneration("new", V1));
        AssertGenerations("new");
        AssertFrameworks();
    }

    [TestMethod]
    public async Task EarlierDeployedGenerations_AreDeleted_ExceptThoseThatAreNeeded()
    {
        _folders.AddImageGeneration("image", V1);

        // One that the machine has compiled itself, and one that an older image knows.
        _folders.Unpack(_folders.CreateGeneration("compiled", "0.1.0-g8"), _folders.Melody);
        await InstallAsync(_folders.CreateGeneration("a", V2));
        await InstallAsync(_folders.CreateGeneration("other-image", "0.1.0-g9"), running: "a");
        new GenerationStore($"{_folders.Melody}/bin").SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = "other-image" });
        await InstallAsync(_folders.CreateGeneration("b", "0.1.0-g3"), running: "a");
        AssertGenerations("a", "b", "compiled", "other-image");

        // B works, so A is the previous one.
        Record("b", "a");
        await InstallAsync(_folders.CreateGeneration("c", "0.1.0-g4"), running: "b");
        AssertGenerations("a", "b", "c", "compiled", "other-image");
        Record("c", "b");
        await InstallAsync(_folders.CreateGeneration("d", "0.1.0-g4"), running: "c");
        AssertGenerations("b", "c", "compiled", "d", "other-image");
        AssertFrameworks("0.1.0-g3", "0.1.0-g4", "0.1.0-g8", "0.1.0-g9");

        // D has failed. Its id stays in the record, but nothing starts it again.
        BootRecord record = CreateGenerations().LoadBootRecord(out _);
        record.RejectedGenerationId = "d";
        CreateGenerations().SaveBootRecordAtomic(record);
        await InstallAsync(_folders.CreateGeneration("e", "0.1.0-g4"), running: "c");
        AssertGenerations("b", "c", "compiled", "e", "other-image");
    }

    [TestMethod]
    public async Task DamagedRecord_KeepsEverything()
    {
        _folders.AddImageGeneration("image", V1);
        await InstallAsync(_folders.CreateGeneration("a", V2));
        File.WriteAllText($"{_folders.Melody}/bin/boot-record.image.json", "{");
        await InstallAsync(_folders.CreateGeneration("b", V2));
        AssertGenerations("a", "b");
    }

    [TestMethod]
    public async Task InterruptedWrite_LeavesNothingThatCanStart()
    {
        _folders.AddImageGeneration("image", V1);
        DeploymentRequest request = _folders.CreateGeneration("new", V2);
        for (int count = 0; count < request.Files.Length; count++)
        {
            int left = count;
            await Assert.ThrowsExactlyAsync<IOException>(() => InstallAsync(request, open: hash => left-- > 0 ? new MemoryStream(_folders.Stored[hash]) : throw new IOException("The end.")));
            AssertGenerations();
            AssertFrameworks();

            // It would take the space of the log and of the boot record.
            AssertNothingIsLeft();
        }

        // After a power loss, the next one removes what is left.
        Directory.CreateDirectory($"{_folders.Melody}/bin/.deploy-new/services");
        Directory.CreateDirectory($"{_folders.Melody}/shared/.deploy-{V2}");
        await InstallAsync(_folders.CreateGeneration("next", V2));
        AssertGenerations("next");
        AssertNothingIsLeft();
    }

    [TestMethod]
    public async Task FullDisk_RefusesAGeneration_BeforeItIsFull()
    {
        _folders.AddImageGeneration("image", V1);
        DeploymentRequest request = _folders.CreateGeneration("new", V2);
        long needed = request.Files.Where(static file => file.Path.StartsWith("bin/", StringComparison.Ordinal)).Sum(static file => file.Length) + DeploymentStorage.MinFreeSpace;
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<IOException>(() => InstallAsync(request, freeSpace: needed - 1))).Message, "The disk of the machine has 32 MiB left. The generation needs 1 MiB, and 32 MiB have to stay free");
        AssertGenerations();
        AssertNothingIsLeft();
        await InstallAsync(request, freeSpace: needed);
        AssertGenerations("new");
    }

    [TestMethod]
    public async Task WrongGeneration_IsRefused()
    {
        string other = SystemImageInfo.CurrentArchitecture == "x64" ? "arm64" : "x64";
        _folders.AddImageGeneration("image", V1);
        await AssertRefusedAsync("is the one of the generation 'other'", _folders.CreateGeneration("new", V2, change: static manifest => manifest.GenerationId = "other"));
        await AssertRefusedAsync("needs XenoAtom.Melody.App 0.1.0-g7, and the request brings", _folders.CreateGeneration("new", V2, change: static manifest => manifest.FrameworkVersion = "0.1.0-g7"));
        await AssertRefusedAsync($"is for {other}, and this machine is {SystemImageInfo.CurrentArchitecture}", _folders.CreateGeneration("new", V2, change: manifest => manifest.Architecture = other));
        await AssertRefusedAsync("does not have the file 'services/a/a.dll'", _folders.CreateGeneration("new", V2, change: static manifest => manifest.Files.Remove("services/a/a.dll")));
        await AssertRefusedAsync("Missing verified generation file 'b.dll'", _folders.CreateGeneration("new", V2, change: static manifest => manifest.Files["b.dll"] = new string('0', 64)));
        await AssertRefusedAsync("SHA-256 mismatch", _folders.CreateGeneration("new", V2, change: static manifest => manifest.FrameworkAssemblies["XenoAtom.Melody.dll"] = new string('0', 64)));

        async Task AssertRefusedAsync(string expected, DeploymentRequest request)
        {
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<InvalidDataException>(() => InstallAsync(request))).Message, expected);
            AssertGenerations();
        }
    }

    [TestMethod]
    public async Task SameIdWithOtherContent_IsNotMixedUp()
    {
        _folders.AddImageGeneration("image", V1);
        await InstallAsync(_folders.CreateGeneration("new", V2, "first"));
        await InstallAsync(_folders.CreateGeneration("new", V2, "second"));
        Assert.AreEqual("second new", File.ReadAllText($"{_folders.Melody}/bin/gen-new/XenoAtom.Melody.System.dll"));

        Record("new", "image");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<InvalidDataException>(() => InstallAsync(_folders.CreateGeneration("new", V2, "third")))).Message, "with the id 'new', which it still needs");
        await InstallAsync(_folders.CreateGeneration("new", V2, "second"));
        Assert.AreEqual("second new", File.ReadAllText($"{_folders.Melody}/bin/gen-new/XenoAtom.Melody.System.dll"));
    }

    [TestMethod]
    public async Task DamagedFramework_IsReplaced_UnlessAGenerationUsesIt()
    {
        _folders.AddImageGeneration("image", V1);
        await InstallAsync(_folders.CreateGeneration("a", V2));
        string framework = $"{_folders.Melody}/shared/XenoAtom.Melody.App/{V2}/XenoAtom.Melody.dll";
        File.WriteAllText(framework, "damaged");
        Record("a", "image");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<InvalidDataException>(() => InstallAsync(_folders.CreateGeneration("b", V2), running: "a"))).Message, $"another framework with the version {V2}");

        File.Delete($"{_folders.Melody}/bin/boot-record.image.json");
        await InstallAsync(_folders.CreateGeneration("b", V2));
        AssertGenerations("b");
        Assert.AreEqual($"framework {V2}", File.ReadAllText(framework));
    }

    [TestMethod]
    public async Task Services_AreDeletedWhenNobodyUsesThem()
    {
        DeploymentStorage storage = _folders.CreateStorage();
        await storage.CleanServicesAsync([]);
        DeployedFile file = _folders.Store("a.dll", new string('a', 5000));
        string first = await storage.WriteServiceAsync("a.b", 1, [file], OpenAsync);
        string second = await storage.WriteServiceAsync("a.b", 2, [file], OpenAsync);
        await storage.WriteServiceAsync("a.c", 3, [file], OpenAsync);
        Assert.AreEqual(8192 * 2, storage.GetServicesSize([first, second, "services/a.b", "/melody/bin"]));
        await storage.CleanServicesAsync([second, "services/a.b"]);
        CollectionAssert.AreEqual(new[] { $"{_folders.Services}/a.b" }, Directory.GetDirectories(_folders.Services).Select(static path => path.Replace('\\', '/')).ToArray());
        Assert.IsFalse(Directory.Exists(first));
        Assert.IsTrue(File.Exists($"{second}/a.dll"));

        Task<Stream> OpenAsync(string hash, CancellationToken cancellationToken) => Task.FromResult<Stream>(new MemoryStream(_folders.Stored[hash]));
    }

    private Task InstallAsync(DeploymentRequest request, string running = "image", Func<string, Stream>? open = null, long? freeSpace = null)
    {
        Assert.IsNull(DeploymentCheck.FindProblem(request, 0));
        return _folders.CreateStorage(freeSpace).InstallGenerationAsync(request.Id, running, request.Files, (hash, _) => Task.FromResult(open?.Invoke(hash) ?? new MemoryStream(_folders.Stored[hash])));
    }

    /// <summary>Does what PID 1 does after the confirmation.</summary>
    private void Record(string confirmed, string previous) => CreateGenerations().SaveBootRecordAtomic(new BootRecord { ConfirmedGenerationId = confirmed, PreviousGenerationId = previous });

    private GenerationStore CreateGenerations()
    {
        var generations = new GenerationStore($"{_folders.Melody}/bin") { SharedFrameworksRoot = $"{_folders.Melody}/shared" };
        generations.UseImage($"{_folders.Melody}/../image/bin");
        return generations;
    }

    private void AssertNothingIsLeft()
    {
        CollectionAssert.AreEqual(Array.Empty<string>(), GetNames($"{_folders.Melody}/bin", ".*"));
        CollectionAssert.AreEqual(Array.Empty<string>(), GetNames($"{_folders.Melody}/shared", ".*"));
    }

    private void AssertGenerations(params string[] expected) => CollectionAssert.AreEqual(expected.Select(static id => "gen-" + id).ToArray(), GetNames($"{_folders.Melody}/bin", "gen-*"));

    private void AssertFrameworks(params string[] expected) => CollectionAssert.AreEqual(expected, GetNames($"{_folders.Melody}/shared/XenoAtom.Melody.App", "*"));

    private static string[] GetNames(string folder, string pattern) => Directory.Exists(folder) ? [.. Directory.GetDirectories(folder, pattern).Select(static path => Path.GetFileName(path)).Order(StringComparer.Ordinal)] : [];
}
