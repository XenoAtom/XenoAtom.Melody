// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class KernelCrashLogTests
{
    private static readonly DateTime FirstBoot = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime SecondBoot = FirstBoot.AddMinutes(1);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-pstore-").FullName;

    private string Pstore => Path.Combine(_root, "pstore");

    private string Run => Path.Combine(_root, "run");

    private string Disk => Path.Combine(_root, "disk");

    [TestInitialize]
    public void CreateStorage() => Directory.CreateDirectory(Pstore);

    [TestCleanup]
    public void DeleteStorage() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void PartsAreInTheOrderOfTheLog()
    {
        // The kernel writes the end of the log first, and may cross a second.
        KernelCrash crash = KernelCrashLog.Parse([
            (FirstBoot.AddSeconds(1), "Panic#1 Part3\n<6>[    0.1] first\n"),
            (FirstBoot, "Panic#1 Part1\n<0>[    0.3] Kernel panic - not syncing: Attempted to kill init! exitcode=0x00000006\n"),
            (FirstBoot, "Panic#1 Part2\n<6>[    0.2] second\n"),
        ]).Single();

        Assert.IsTrue(crash.IsPanic);
        Assert.AreEqual(FirstBoot, crash.Time.UtcDateTime);
        Assert.AreEqual("<6>[    0.1] first\n<6>[    0.2] second\n<0>[    0.3] Kernel panic - not syncing: Attempted to kill init! exitcode=0x00000006\n", crash.Log);
        Assert.AreEqual("Kernel panic - not syncing: Attempted to kill init! exitcode=0x00000006", crash.Cause);
    }

    [TestMethod]
    public void TheCauseIsTheFatalErrorOfPid1()
    {
        KernelCrash crash = KernelCrashLog.Parse([(FirstBoot,
            "Panic#1 Part1\n<14>[    1.0] melody-init: [bootstrap] step\n<10>[    1.1] melody-init: Unhandled exception: System.InvalidOperationException: bad\n<10>[    1.1] melody-init:    at X()\n<0>[    1.2] Kernel panic - not syncing: Attempted to kill init!\n")]).Single();
        Assert.AreEqual("melody-init: Unhandled exception: System.InvalidOperationException: bad", crash.Cause);
        StringAssert.Contains(crash.Format(), "cause       melody-init: Unhandled exception");
    }

    [TestMethod]
    [DataRow("Attempted to kill init! exitcode=0x0000000b", "init[1]: segfault at 123456789 ip 000055f96cf1d319 sp 00007ffe0e30dcf0 error 6 in init[51a319,55f96cc70000+399000]")]
    [DataRow("Fatal exception in interrupt", "Kernel panic - not syncing: Fatal exception in interrupt")]
    public void AFaultIsTheCauseOnlyWhenItEndedPid1(string panic, string cause)
    {
        // PID 1 also logs what ended the boot before this one.
        string log = $"""
            <11>[    1.918679] melody-init: [crash] An earlier boot failed at 2026-12-22 15:01:30 UTC (Panic): Kernel panic - not syncing: earlier
            <6>[    2.000000] app[70]: segfault at 0 ip 0000000000000001 sp 0000000000000002 error 4 in app[1,2+3]
            <0>[    4.264496] init[1]: segfault at 123456789 ip 000055f96cf1d319 sp 00007ffe0e30dcf0 error 6 in init[51a319,55f96cc70000+399000]
            <6>[    4.291994] traps: init[1] general protection fault ip:7f337cb5570b sp:7ffe0e30d910 error:0 in ld-musl-x86_64.so.1[4270b,7f337cb27000+59000]
            <0>[    4.293396] Kernel panic - not syncing: {panic}
            <0>[    4.300000] Rebooting in 10 seconds..
            """.ReplaceLineEndings("\n");
        Assert.AreEqual(cause, new KernelCrash("Panic", FirstBoot, log).Cause);
    }

    [TestMethod]
    [DataRow("<11>[    1.0] melody-init: [crash] An earlier boot failed: init[1]: segfault at 1")]
    [DataRow("<6>[    1.0] app[70]: segfault at 1")]
    [DataRow("<10>[    1.0] other: unrelated critical message")]
    [DataRow("<10>[    1.0] melody-init:    at TruncatedStack()")]
    public void EarlierErrorsAreNotTheCauseOfTheCurrentPanic(string earlier)
    {
        const string Panic = "Kernel panic - not syncing: Attempted to kill init! exitcode=0x00000006";
        var crash = new KernelCrash("Panic", FirstBoot, $"{earlier}\n<0>[    2.0] {Panic}\n");
        Assert.AreEqual(Panic, crash.Cause);
    }

    [TestMethod]
    [DataRow("<10>melody-init: [bootstrap] message", "melody-init: [bootstrap] message")]
    [DataRow("<0>Kernel panic - not syncing: fault", "Kernel panic - not syncing: fault")]
    [DataRow("<10>[    1.0] melody-init: bad\r\u001b\u2028\u2029text", "melody-init: bad    text")]
    public void CauseIsSafeForRecoveryWithOrWithoutKernelTimestamps(string line, string cause)
        => Assert.AreEqual(cause, new KernelCrash("Panic", FirstBoot, line).Cause);

    [TestMethod]
    public void ALongCauseCannotOverflowTheReport()
    {
        var crash = new KernelCrash("Panic", FirstBoot, "<10>[    1.0] melody-init: " + new string('x', 100_000) + "\nend\n");
        Assert.IsLessThanOrEqualTo(1024, crash.Cause.Length);
        Assert.AreEqual(CrashReport.MaxLength, crash.Format().Length);
        StringAssert.EndsWith(crash.Format(), "end\n");
    }

    [TestMethod]
    public void EachBootIsAFailureOfItsOwn()
    {
        // An oops then the panic it causes, in one boot. The next boot uses the same names.
        List<KernelCrash> crashes = KernelCrashLog.Parse([
            (FirstBoot, "Oops#1 Part1\noops end"), (FirstBoot, "Oops#1 Part2\noops start"),
            (FirstBoot, "Panic#2 Part1\npanic end"), (FirstBoot, "Panic#2 Part2\npanic start"),
            (SecondBoot, "Oops#1 Part1\nother oops"), (SecondBoot, "Panic#2 Part1\nother panic"),
            (SecondBoot, "not a record"), (SecondBoot, string.Empty),
        ]);
        CollectionAssert.AreEqual(new[] { "oops start\noops end\n", "panic start\npanic end\n", "other oops\n", "other panic\n" }, crashes.Select(static c => c.Log).ToArray());
        Assert.AreEqual(2, crashes.Count(static c => c.IsPanic));
        Assert.AreEqual("unknown cause", crashes[0].Cause);
    }

    [TestMethod]
    public void MissingFirstPartDoesNotAttachALaterBootToAnEarlierOne()
    {
        List<KernelCrash> crashes = KernelCrashLog.Parse([
            (FirstBoot, "Panic#1 Part1\n<0>Kernel panic - not syncing: first"),
            (SecondBoot, "Panic#1 Part2\n<10>melody-init: second"),
            (SecondBoot, "Panic#1 Part3\nstart"),
        ]);
        Assert.AreEqual(2, crashes.Count);
        Assert.AreEqual("Kernel panic - not syncing: first", crashes[0].Cause);
        Assert.AreEqual("melody-init: second", crashes[1].Cause);
        Assert.AreEqual(SecondBoot, crashes[1].Time.UtcDateTime);
    }

    [TestMethod]
    public void SlowWritesWithoutARebootGapStillCountAsOnePanic()
    {
        KernelCrash crash = KernelCrashLog.Parse([
            (FirstBoot, "Panic#1 Part1\nend"),
            (FirstBoot.AddSeconds(6), "Panic#1 Part2\nmiddle"),
            (FirstBoot.AddSeconds(12), "Panic#1 Part3\nstart"),
        ]).Single();
        Assert.AreEqual("start\nmiddle\nend\n", crash.Log);
    }

    [TestMethod]
    public void CorruptHeadersCannotTriggerCrashRecovery()
    {
        Assert.IsEmpty(KernelCrashLog.Parse([
            (FirstBoot, "Panic Part1\nnot a record"),
            (FirstBoot, "Panic#bad Part1\nnot a record"),
            (FirstBoot, "Panic#1 Part0\nnot a record"),
            (FirstBoot, "Panic#1 Part1"),
            (FirstBoot, "Panic#1 Part1\n"),
            (FirstBoot, "Panic\r#1 Part1\nnot a record"),
        ]));
    }

    [TestMethod]
    public void ReportsMoveToTheDiskWhenTheBootSucceeds()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        WriteRecord("dmesg-efi_pstore-2", "Panic#1 Part1\nsecond", SecondBoot);
        WriteRecord("dmesg-efi_pstore-3.enc.z", "unreadable", SecondBoot);

        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        Assert.AreEqual(2, log.Crashes.Count);
        Assert.AreEqual(2, new CrashReportStore(Run).ListReports().Count);
        Assert.AreEqual(3, Directory.GetFiles(Pstore).Length, "A boot that fails again must find them.");

        log.SaveAndClear(Disk);
        IReadOnlyList<string> reports = new CrashReportStore(Disk).ListReports();
        Assert.AreEqual("000002-kernel-0.txt", Path.GetFileName(reports[0]));
        StringAssert.Contains(File.ReadAllText(reports[0]), "second");
        Assert.AreEqual(2, reports.Count);
        Assert.AreEqual(0, new CrashReportStore(Run).ListReports().Count);
        Assert.AreEqual(0, Directory.GetFiles(Pstore).Length);
        Assert.AreEqual(0, log.Crashes.Count);
    }

    [TestMethod]
    public void ConfirmationClearsOnlyTheRecordsSeenAtBoot()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        WriteRecord("console-ramoops-0", "unrelated", FirstBoot);
        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        WriteRecord("dmesg-efi_pstore-2", "Oops#1 Part1\ncurrent", SecondBoot);
        log.Read();
        Assert.AreEqual(1, log.Crashes.Count);
        log.SaveAndClear(Disk);
        log.SaveAndClear(Disk);
        CollectionAssert.AreEquivalent(new[] { "console-ramoops-0", "dmesg-efi_pstore-2" },
            Directory.GetFiles(Pstore).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void ReadingTheRecordsAloneCopiesNothingAndErasesOnlyOnRequest()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        string unreadable = Path.Combine(Pstore, "dmesg-efi_pstore-2");
        WriteRecord("dmesg-efi_pstore-2", "Panic#1 Part1\nsecond", SecondBoot);
        var log = new KernelCrashLog(Pstore, Run);
        using (new FileStream(unreadable, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.IsTrue(log.ReadRecords(out IOException? failure));
            Assert.IsNotNull(failure);
        }

        Assert.AreEqual("first\n", log.Crashes.Single().Log);
        Assert.IsFalse(Directory.Exists(Run));
        Assert.HasCount(2, Directory.GetFiles(Pstore));
        Assert.IsFalse(log.ReadRecords(out _), "The records to erase are those of the first call.");
        Assert.IsNull(log.EraseRecords());
        Assert.AreEqual(unreadable, Directory.GetFiles(Pstore).Single());
        Assert.HasCount(1, log.Crashes);
    }

    [TestMethod]
    public void AnUnreadableRecordDoesNotHideOrEraseOtherFailures()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        WriteRecord("dmesg-efi_pstore-2", "Panic#1 Part1\nsecond", SecondBoot);
        string unreadable = Path.Combine(Pstore, "dmesg-efi_pstore-1");
        var log = new KernelCrashLog(Pstore, Run);
        using (new FileStream(unreadable, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Throws<IOException>(log.Read);
        Assert.AreEqual("second\n", log.Crashes.Single().Log);
        log.SaveAndClear(Disk);
        Assert.AreEqual(unreadable, Directory.GetFiles(Pstore).Single());
    }

    [TestMethod]
    public void AnOversizedRecordIsCutAndErased()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\n<0>Kernel panic - not syncing: fault\n" + new string('x', 100_000), FirstBoot);
        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        Assert.AreEqual("Kernel panic - not syncing: fault", log.Crashes.Single().Cause);
        Assert.IsLessThanOrEqualTo(16 * 1024, log.Crashes.Single().Log.Length);
        log.SaveAndClear(Disk);
        Assert.IsEmpty(Directory.GetFiles(Pstore));
    }

    [TestMethod]
    public void NoReportCopyLeavesTheFirmwareIntact()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        File.WriteAllText(Run, "not a directory");
        var log = new KernelCrashLog(Pstore, Run);
        Assert.Throws<Exception>(log.Read);
        Assert.AreEqual(1, log.Crashes.Count);
        log.SaveAndClear(null);
        Assert.AreEqual(1, Directory.GetFiles(Pstore).Length);
    }

    [TestMethod]
    public void OneFailedEraseDoesNotPreventTheRest()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        WriteRecord("dmesg-efi_pstore-2", "Panic#1 Part1\nsecond", SecondBoot);
        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        string blocked = Directory.EnumerateFiles(Pstore).First();
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        Assert.Throws<Exception>(() => log.SaveAndClear(Disk));
        Assert.IsEmpty(Directory.GetFiles(Pstore));
        Assert.AreEqual(2, new CrashReportStore(Disk).ListReports().Count);
    }

    [TestMethod]
    public void WithoutADiskTheReportsStayInMemory()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        log.SaveAndClear(null);
        Assert.AreEqual(1, new CrashReportStore(Run).ListReports().Count);
        Assert.AreEqual(0, Directory.GetFiles(Pstore).Length);
    }

    [TestMethod]
    public void AFullDiskDoesNotKeepThePastFailures()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\nfirst", FirstBoot);
        File.WriteAllText(Disk, "not a directory");
        var log = new KernelCrashLog(Pstore, Run);
        log.Read();
        Assert.Throws<Exception>(() => log.SaveAndClear(Disk));
        Assert.AreEqual(0, Directory.GetFiles(Pstore).Length);
        Assert.AreEqual(1, new CrashReportStore(Run).ListReports().Count);
    }

    [TestMethod]
    public void ALongLogKeepsItsEnd()
    {
        var crash = new KernelCrash("Panic", FirstBoot, new string('x', 100_000) + "\u001b[31m the end\n");
        string report = crash.Format();
        Assert.AreEqual(CrashReport.MaxLength, report.Length);
        StringAssert.EndsWith(report, " [31m the end\n");
    }

    [TestMethod]
    [DataRow("quiet", true, null)]
    [DataRow("efi_pstore.pstore_disable=0", true, null)]
    [DataRow("efi_pstore.pstore_disable=1", false, null)]
    [DataRow("efi-pstore.pstore_disable=Y", false, null)]
    [DataRow("efi_pstore.pstore_disable", false, null)]
    [DataRow("melody.test_crash=managed", true, "managed")]
    [DataRow("melody.test_crash=other", true, null)]
    public void TheCommandLineControlsIt(string commandLine, bool enabled, string? testCrash)
    {
        BootConfig config = BootConfig.Parse(commandLine);
        Assert.AreEqual(enabled, config.EfiCrashLogEnabled);
        Assert.AreEqual(testCrash, config.TestCrash);
    }

    private void WriteRecord(string name, string text, DateTime time)
    {
        string path = Path.Combine(Pstore, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, time);
    }
}
