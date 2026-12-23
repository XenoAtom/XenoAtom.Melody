// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DevlinkService;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The PCs that a machine lets in, and their file.</summary>
[TestClass]
public sealed class PairedPcsTests
{
    private const string LaptopKey = "1111111111111111111111111111111111111111111111111111111111111111", TabletKey = "2222222222222222222222222222222222222222222222222222222222222222";

    private static readonly string s_firstKey = new('a', 64);

    private readonly string _folder = Directory.CreateTempSubdirectory("melody-pcs-").FullName;
    private readonly PairingFile _pairing = PairingFile.Create("lab-pc", s_firstKey);

    private string FilePath => Path.Combine(_folder, PairedPcs.FileName);

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void APcThatWasAdded_StaysUntilItIsRemoved()
    {
        PairedPcs pcs = Create();
        Assert.AreSequenceEqual([new PairedPc(null, s_firstKey)], pcs.List());
        Assert.IsTrue(pcs.Add("laptop", LaptopKey));
        Assert.IsTrue(pcs.Add("tablet", TabletKey));
        Assert.IsFalse(pcs.Add("laptop", LaptopKey), "The PC got no answer the first time, and asks again.");
        PairedPc[] all = [new(null, s_firstKey), new("laptop", LaptopKey), new("tablet", TabletKey)];
        Assert.AreSequenceEqual(all, pcs.List());
        Assert.AreSequenceEqual(all, Create().List());
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));

        Assert.AreEqual(LaptopKey, pcs.Remove("laptop"));
        Assert.IsNull(pcs.Find(LaptopKey));
        Assert.AreEqual("tablet", pcs.Find(TabletKey)!.Name);
        Assert.AreSequenceEqual([all[0], all[2]], Create().List());
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, Assert.ThrowsExactly<JsonRpcException>(() => pcs.Remove("laptop")).Code);
        Assert.HasCount(1, Directory.GetFileSystemEntries(_folder), "Nothing else is left there.");
    }

    [TestMethod]
    public void WhatIsNotPossible_ChangesNothing()
    {
        PairedPcs pcs = Create();
        pcs.Add("laptop", LaptopKey);
        byte[] before = File.ReadAllBytes(FilePath);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Refuse("Laptop", TabletKey).Code);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Refuse("tablet", "abc").Code);
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Refuse("tablet", LaptopKey.Replace('1', 'B')).Code);
        Assert.Contains("has paired the machine", Refuse("first", s_firstKey).Message);
        Assert.Contains("with the name 'laptop'", Refuse("tablet", LaptopKey).Message);
        Assert.Contains("Another PC has the name 'laptop'", Refuse("laptop", TabletKey).Message);
        Assert.AreSequenceEqual(before, File.ReadAllBytes(FilePath));

        for (int i = pcs.List().Length; i < PairedPcs.MaxCount; i++) pcs.Add($"pc{i}", $"{i:x64}");
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, Refuse("tablet", TabletKey).Code);
        Assert.HasCount(PairedPcs.MaxCount, Create().List());

        JsonRpcException Refuse(string name, string key) => Assert.ThrowsExactly<JsonRpcException>(() => pcs.Add(name, key));
    }

    [TestMethod]
    public void AMachineThatIsPairedAgain_KnowsNobodyOfBefore()
    {
        Create().Add("laptop", LaptopKey);
        PairingFile again = PairingFile.Create("lab-pc", TabletKey);
        var pcs = new PairedPcs(_folder, again, LogManager.GetLogger("test"));
        Assert.AreSequenceEqual([new PairedPc(null, TabletKey)], pcs.List());
        pcs.Add("desk", s_firstKey);
        Assert.AreSequenceEqual([new PairedPc(null, TabletKey), new PairedPc("desk", s_firstKey)], new PairedPcs(_folder, again, LogManager.GetLogger("test")).List());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("{")]
    [DataRow("""{ "format": 2, "machineKey": "$", "pcs": [] }""")]
    [DataRow("""{ "format": 1, "machineKey": "$" }""")]
    [DataRow("""{ "format": 1, "machineKey": "$", "pcs": [ null ] }""")]
    [DataRow("""{ "format": 1, "machineKey": "$", "pcs": [ { "name": "laptop", "key": "x" } ] }""")]
    [DataRow("""{ "format": 1, "machineKey": "$", "pcs": [ { "name": null, "key": "1111111111111111111111111111111111111111111111111111111111111111" } ] }""")]
    [DataRow("""{ "format": 1, "machineKey": "$", "pcs": [ { "name": "laptop", "key": "1111111111111111111111111111111111111111111111111111111111111111", "until": "2027-01-01" } ] }""")]
    public void AFileThatCannotBeUsed_LetsOnlyTheFirstPcIn(string content)
    {
        File.WriteAllText(FilePath, content.Replace("$", _pairing.GetMachineKeyHash()));
        PairedPcs pcs = Create();
        Assert.AreSequenceEqual([new PairedPc(null, s_firstKey)], pcs.List());

        // The next change writes it again.
        pcs.Add("laptop", LaptopKey);
        Assert.HasCount(2, Create().List());
    }

    private PairedPcs Create() => new(_folder, _pairing, LogManager.GetLogger("test"));
}
