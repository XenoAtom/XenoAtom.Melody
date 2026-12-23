// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService.Tests;

[TestClass]
public sealed class CrashStoreTests
{
    private static readonly Guid s_boot = Guid.NewGuid();
    private static readonly DateTimeOffset s_time = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-crash-store-").FullName;

    private string Reports => Path.Combine(_root, "reports");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void TheTwoPartsOfACrash_BecomeOneReport_WhicheverComesFirst(bool isRuntimeFirst)
    {
        var store = new CrashStore(Reports);
        CrashRecord runtime = Runtime(7), dump = Dump(7) with { Time = s_time.AddSeconds(1) };
        CrashInfo first = isRuntimeFirst ? store.Add(runtime, "stacks\n", false)! : store.Add(dump, "registers\n", true)!;
        Assert.IsTrue(store.HasOtherPart(isRuntimeFirst ? dump : runtime));
        CrashInfo joined = isRuntimeFirst ? store.Add(dump, "registers\n", true)! : store.Add(runtime, "stacks\n", false, static () => throw new AssertFailedException("It has counted already."))!;

        Assert.AreEqual(new CrashInfo(first.Id, dump.Time, s_boot, "sample.demo", 7, "SIGSEGV", "System.Exception", "Demo.Run"), joined);
        Assert.AreEqual(joined, store.Crashes.Value.Single());
        Assert.AreEqual("stacks\n\nregisters\n", store.ReadReport(joined.Id));
        Assert.IsFalse(store.HasOtherPart(dump));
        Assert.HasCount(1, Directory.GetFiles(Reports));

        var next = new CrashStore(Reports);
        next.Synchronize();
        Assert.AreEqual(joined, next.Crashes.Value.Single());
        Assert.AreEqual("stacks\n\nregisters\n", next.ReadReport(joined.Id));
    }

    [TestMethod]
    public void AfterARestart_ThePartsStillFindEachOther()
    {
        new CrashStore(Reports).Add(Dump(7), "registers\n", true);
        var store = new CrashStore(Reports);
        Assert.AreEqual("Demo.Run", store.Add(Runtime(7), "stacks\n", false)!.Method);
        Assert.HasCount(1, store.Crashes.Value);
    }

    [TestMethod]
    public void PartsOfOtherCrashes_StayApart()
    {
        var store = new CrashStore(Reports);
        store.Add(Dump(7), "dump", true);
        CrashRecord[] others =
        [
            Runtime(8), Runtime(7) with { Boot = Guid.NewGuid() }, Runtime(7) with { Component = "sample.other" }, Runtime(7) with { Time = s_time.AddMinutes(6) }, Runtime(7) with { Time = s_time.AddMinutes(-6) },
        ];
        foreach (CrashRecord other in others) Assert.IsFalse(store.HasOtherPart(other));
        // The process id is used again. Each crash has its own two parts.
        Assert.IsFalse(store.HasOtherPart(Dump(7)));
        store.Add(Dump(7) with { Time = s_time.AddMinutes(1) }, "later dump", true);
        store.Add(Runtime(7), "stacks", false);
        CollectionAssert.AreEqual(new[] { "later dump", "stacks\ndump" }, store.Crashes.Value.Select(crash => store.ReadReport(crash.Id)).ToArray());
        store.Add(Runtime(8), "stacks 8", false);
        store.Add(Runtime(8) with { Time = s_time.AddMinutes(1) }, "later stacks 8", false);
        store.Add(Dump(8), "dump 8", true);
        CollectionAssert.AreEqual(new[] { "later stacks 8", "stacks 8\ndump 8" }, store.Crashes.Value.Take(2).Select(crash => store.ReadReport(crash.Id)).ToArray());

        // Nobody knows the boot of an old file, and process ids are the same in each boot.
        store.Add(Dump(9) with { Boot = Guid.Empty }, "old", true);
        Assert.IsFalse(store.HasOtherPart(Runtime(9) with { Boot = Guid.Empty }));
    }

    [TestMethod]
    public void AnUnknownComponent_GetsTheOneOfTheOtherPart()
    {
        var store = new CrashStore(Reports);
        store.Add(Dump(7) with { Component = CrashReport.UnknownComponent }, "dump", true);
        Assert.AreEqual("sample.demo", store.Add(Runtime(7), "stacks", false)!.Component);
    }

    [TestMethod]
    public void OnlyTheLatestStay_ForEachComponentAndInAll()
    {
        var store = new CrashStore(Reports);
        for (int i = 1; i <= 7; i++) store.Add(Dump(i), $"{i}", true);
        CollectionAssert.AreEqual(new[] { 7, 6, 5, 4, 3 }, store.Crashes.Value.Select(static crash => crash.ProcessId).ToArray());
        for (int i = 0; i < 60; i++) store.Add(Dump(100 + i) with { Component = $"sample.c{i / 5}" }, "other", true);
        Assert.HasCount(50, store.Crashes.Value);
        Assert.HasCount(50, Directory.GetFiles(Reports));
        Assert.AreEqual(159, store.Crashes.Value[0].ProcessId);
        Assert.IsNull(store.ReadReport("000001-sample.demo-1"));

        var next = new CrashStore(Reports);
        next.Synchronize();
        CollectionAssert.AreEqual(store.Crashes.Value, next.Crashes.Value);
    }

    [TestMethod]
    public void ACrashThatIsNotAllowed_IsNotStored()
    {
        var store = new CrashStore(Reports);
        Assert.IsNull(store.Add(Runtime(7), "stacks", false, static () => false));
        Assert.IsEmpty(store.Crashes.Value);
    }

    [TestMethod]
    public void WithoutADisk_CrashesWaitInMemory()
    {
        File.WriteAllText(Reports, "not a directory");
        var store = new CrashStore(Reports);
        Assert.Throws<IOException>(() => store.Add(Runtime(1), "a file that System keeps", false));
        store.Add(Dump(1), "one", true);
        CrashInfo second = store.Add(Dump(2), "two", true)!;
        CrashInfo joined = store.Add(Runtime(2), "stacks", true)!;
        Assert.AreEqual(second.Id, joined.Id);
        Assert.IsTrue(store.HasUnsaved);
        Assert.HasCount(2, store.Crashes.Value);
        Assert.AreEqual("stacks\ntwo", store.ReadReport(joined.Id));
        Assert.Throws<IOException>(store.Synchronize);

        File.Delete(Reports);
        store.Synchronize();
        Assert.IsFalse(store.HasUnsaved);
        CollectionAssert.AreEqual(new[] { "000002-sample.demo-2", "000001-sample.demo-1" }, store.Crashes.Value.Select(static crash => crash.Id).ToArray());
        Assert.AreEqual("stacks\ntwo", store.ReadReport("000002-sample.demo-2"));
        Assert.HasCount(2, Directory.GetFiles(Reports));
    }

    [TestMethod]
    public void WithoutADisk_TheMemoryHasALimit()
    {
        File.WriteAllText(Reports, "not a directory");
        var store = new CrashStore(Reports);
        for (int i = 1; i <= CrashStore.MaxUnsaved + 3; i++) store.Add(Dump(i), "dump", true);
        Assert.HasCount(CrashStore.MaxUnsaved, store.Crashes.Value);
        Assert.AreEqual(CrashStore.MaxUnsaved + 3, store.Crashes.Value[0].ProcessId);
    }

    [TestMethod]
    public void ADamagedFile_HidesNoOther()
    {
        var store = new CrashStore(Reports);
        store.Add(Dump(1), "one", true);
        File.WriteAllText(Path.Combine(Reports, "000002-sample.demo-2.txt"), "{\"time\":");
        File.WriteAllText(Path.Combine(Reports, "000003-sample.demo-3.txt"), "");
        File.WriteAllText(Path.Combine(Reports, "000004-sample.demo-4.txt.partial"), "interrupted");
        var next = new CrashStore(Reports);
        next.Synchronize();
        Assert.AreEqual(1, next.Crashes.Value.Single().ProcessId);
        next.Add(Dump(5), "five", true);
        Assert.IsEmpty(Directory.GetFiles(Reports, "*.partial"));
    }

    [TestMethod]
    [DataRow("a")]
    [DataRow("\"")]
    [DataRow("é")]
    [DataRow("😀")]
    [DataRow("a😀")]
    public void AllCrashesFitIntoOneMessage(string part)
    {
        string text = string.Concat(Enumerable.Repeat(part, 1000));
        var record = new CrashRecord(DateTimeOffset.MaxValue, Guid.NewGuid(), new string('c', 128), int.MaxValue, "SIGXFSZ", CrashParts.Runtime, text, text);
        CrashInfo info = record.ToInfo($"999999999-{record.Component}-{int.MaxValue}");
        CrashInfo[] all = [.. Enumerable.Repeat(info, CrashReportStore.MaxReports)];
        // The default options of JSON need more space than those of the connection.
        Assert.IsLessThan((64 * 1024) - 500, JsonSerializer.SerializeToUtf8Bytes(all, CrashJson.Default.CrashInfoArray).Length);
        StringAssert.EndsWith(info.Exception, "characters in all]");
        Assert.IsGreaterThan(50, info.Method!.Length);
    }

    internal static CrashRecord Dump(int processId) => new(s_time, s_boot, "sample.demo", processId, "SIGSEGV", CrashParts.Dump);

    private static CrashRecord Runtime(int processId) => new(s_time, s_boot, "sample.demo", processId, "SIGABRT", CrashParts.Runtime, "System.Exception", "Demo.Run");
}
