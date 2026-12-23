// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using static XenoAtom.Melody.Tests.CoreDumpBuilder;

namespace XenoAtom.Melody.CrashService.Tests;

[TestClass]
public sealed class CrashReportTests
{
    private const int SigAbrt = 6, SigSys = 31;

    private string _root = null!;

    [TestInitialize]
    public void CreateRoot() => _root = Directory.CreateTempSubdirectory("melody-crash-").FullName;

    [TestCleanup]
    public void DeleteRoot() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow(true, "x86_64", "rip", 16)]
    [DataRow(false, "aarch64", "pc", 32)]
    public void CoreSummary_ReadsTheCrashedThreadAndStopsBeforeTheMemory(bool x64, string architecture, string programCounter, int index)
    {
        byte[] core = BuildCore(x64, memoryBytes: 1024 * 1024);
        var stream = new MemoryStream(core);
        ElfCoreSummary summary = ElfCoreSummary.Read(stream);

        Assert.AreEqual(architecture, summary.Architecture);
        Assert.AreEqual(130, summary.ThreadId, "The first thread is the one that crashed.");
        Assert.AreEqual(programCounter, summary.RegisterNames[index]);
        Assert.AreEqual(summary.RegisterNames.Count, summary.Registers.Count);
        Assert.AreEqual(0x7000_0000_1234UL, summary.Registers[index]);
        Assert.AreEqual(SigSegv, summary.Signal!.Value.SignalNumber);
        Assert.AreEqual("/usr/lib/libtest.so+0x3234", summary.Locate(0x7000_0000_1234));
        Assert.IsNull(summary.Locate(0x7000_0000_2000), "The end of a mapping is exclusive.");
        Assert.IsLessThan(8192L, stream.Position);
    }

    [TestMethod]
    public void CoreSummary_RefusesWhatIsNotACoreDump()
    {
        byte[] core = BuildCore(x64: true);
        foreach ((int offset, byte value) in new (int, byte)[] { (0, 0), (4, 1), (16, 2), (18, 3), (64, 1) })
        {
            byte[] changed = [.. core];
            changed[offset] = value;
            Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(changed)), $"offset {offset}");
        }

        // Notes far away, a note larger than its segment, a file list with more entries than bytes, and a stream that ends early.
        byte[] far = [.. core];
        BinaryPrimitives.WriteUInt64LittleEndian(far.AsSpan(64 + 8), ulong.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(far)));
        byte[] large = [.. core];
        BinaryPrimitives.WriteUInt32LittleEndian(large.AsSpan(NotesOffset + 4), uint.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(large)));
        Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(BuildCore(x64: true, fileCount: ulong.MaxValue))));
        Assert.ThrowsExactly<EndOfStreamException>(() => ElfCoreSummary.Read(new MemoryStream(core, 0, NotesOffset + 40)));
    }

    [TestMethod]
    public void CoreSummary_RejectsOversizedNotesAndInvalidMappings()
    {
        byte[] core = BuildCore(x64: true);
        int files = FileNoteOffset(core);
        Assert.IsGreaterThan(NotesOffset, files);

        Reject64(64 + 32, 0); // No notes.
        Reject64(64 + 32, ulong.MaxValue);
        Reject64(64 + 56 + 8, ulong.MaxValue); // The load segment wraps.
        Reject64(files + 8, 0);
        Reject64(files + 32, ulong.MaxValue); // Offset in pages.
        Reject64(files + 24, 1); // End before start.

        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 32), int.MaxValue);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(NotesOffset), 512 * 1024 * 1024);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(core)));

        void Reject64(int offset, ulong value)
        {
            byte[] damaged = [.. core];
            BinaryPrimitives.WriteUInt64LittleEndian(damaged.AsSpan(offset), value);
            Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(damaged)), $"offset {offset}");
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(300)]
    public void CoreSummary_NamesTheProcessAndCountsItsThreads(int threads)
    {
        byte[] core = BuildCore(x64: true, threads: threads);
        var stream = new MemoryStream(core);
        ElfCoreSummary summary = ElfCoreSummary.Read(stream);
        Assert.AreEqual("dotnet", summary.Name);
        Assert.AreEqual("/usr/dotnet/dotnet /demo/Demo.dll", summary.Arguments);
        Assert.AreEqual(910u, summary.Uid);
        Assert.AreEqual(threads, summary.CountThreads(stream));
        Assert.AreEqual(core.Length - 4096, stream.Position, "The memory is not read.");

        // The end of a process that was killed meanwhile.
        if (threads == 1) return;
        stream = new MemoryStream(core, 0, core.Length - 4096 - 100);
        summary = ElfCoreSummary.Read(stream);
        Assert.ThrowsExactly<EndOfStreamException>(() => summary.CountThreads(stream));
    }

    [TestMethod]
    public void CoreSummary_CountsTheThreadsWithoutTheFilesOrWithTooMany()
    {
        byte[] core = BuildCore(x64: true);
        int files = FileNoteOffset(core);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(files - 12), 2); // Another note in place of NT_FILE.
        AssertThreads(core);
        AssertThreads(BuildCore(x64: true, path: "/" + new string('x', 4000), files: 400));

        static void AssertThreads(byte[] core)
        {
            var stream = new MemoryStream(core);
            ElfCoreSummary summary = ElfCoreSummary.Read(stream);
            Assert.IsEmpty(summary.Files);
            Assert.AreEqual(2, summary.CountThreads(stream));
        }
    }

    [TestMethod]
    public void CoreSummary_RefusesToCountTheThreadsOfInvalidNotes()
    {
        byte[] core = BuildCore(x64: true);
        int last = core.AsSpan().LastIndexOf("CORE\0"u8) - 12;
        foreach ((int offset, uint value) in new (int, uint)[] { (0, 100), (4, uint.MaxValue) })
        {
            byte[] damaged = [.. core];
            BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(last + offset), value);
            var stream = new MemoryStream(damaged);
            ElfCoreSummary summary = ElfCoreSummary.Read(stream);
            Assert.ThrowsExactly<InvalidDataException>(() => summary.CountThreads(stream));
        }
    }

    [TestMethod]
    public void CoreSummary_StopsAfterTheRequiredNotesWhenTheKernelOmitsFiles()
    {
        byte[] core = BuildCore(x64: true);
        int files = FileNoteOffset(core);
        // Replace NT_FILE with a register note, without providing its body.
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(files - 12), 2);
        ElfCoreSummary summary = ElfCoreSummary.Read(new MemoryStream(core, 0, files));
        Assert.AreEqual(130, summary.ThreadId);
        Assert.IsEmpty(summary.Files);
        Assert.AreEqual(core.Length, summary.MinimumLength);

        // A declared file note cannot run past the end of PT_NOTE, even if it exceeds the allocation cap.
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(files - 12), 0x46494C45);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(files - 16), uint.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfCoreSummary.Read(new MemoryStream(core)));
    }

    [TestMethod]
    public void CoreSummary_Arm64UsesTheWholeRegisterSetAndTheFilePageSize()
    {
        byte[] core = BuildCore(x64: false);
        int files = FileNoteOffset(core);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(files + 8), 65536);
        Span<byte> registers = core.AsSpan(NotesOffset + 20 + 112);
        for (int i = 0; i < 34; i++) BinaryPrimitives.WriteUInt64LittleEndian(registers[(8 * i)..], (ulong)i + 1);

        ElfCoreSummary summary = ElfCoreSummary.Read(new MemoryStream(core));
        CollectionAssert.AreEqual(new[] { "x29", "x30", "sp", "pc", "pstate" }, summary.RegisterNames.Skip(29).ToArray());
        CollectionAssert.AreEqual(new ulong[] { 30, 31, 32, 33, 34 }, summary.Registers.Skip(29).ToArray());
        Assert.AreEqual("/usr/lib/libtest.so+0x30234", summary.Locate(0x7000_0000_1234));
    }

    [TestMethod]
    public void Report_NamesTheComponentTheSignalAndTheLocation()
    {
        CrashReport report = CreateReport();
        report.Core = ElfCoreSummary.Read(new MemoryStream(BuildCore(x64: true)));
        string text = report.Format();
        StringAssert.Contains(text, "component   melody.demo\n");
        StringAssert.Contains(text, "generation  gen-1\n");
        StringAssert.Contains(text, "process     dotnet, pid 123, thread 130, uid 65534\n");
        StringAssert.Contains(text, "signal      SIGSEGV (11), SEGV_MAPERR, address 0x100000010\n");
        StringAssert.Contains(text, "time        2026-12-22T10:11:12.000Z, 5.0 s after the boot\n");
        StringAssert.Contains(text, "  rip      0000700000001234  /usr/lib/libtest.so+0x3234\n");
        Assert.AreEqual(
            "Component 'melody.demo' of generation 'gen-1' crashed (pid=123): SIGSEGV (11), SEGV_MAPERR, address 0x100000010 at /usr/lib/libtest.so+0x3234.",
            report.Summarize());
    }

    [TestMethod]
    [DataRow(SigAbrt, -6, "SIGABRT (6), sent by pid 16")]
    [DataRow(SigSegv, 0, "SIGSEGV (11), sent by pid 16")]
    [DataRow(SigSegv, 0x80, "SIGSEGV (11), code 128")]
    [DataRow(SigSys, 1, "SIGSYS (31), SYS_SECCOMP, system call 77")]
    [DataRow(5, 1, "SIGTRAP (5), code 1")]
    public void Report_DescribesTheSignal(int signal, int code, string expected)
    {
        CrashReport report = CreateReport(signal, code);
        report.Core = ElfCoreSummary.Read(new MemoryStream(BuildCore(x64: true)));
        StringAssert.Contains(report.Format(), $"signal      {expected}\n");
    }

    [TestMethod]
    public void Report_IsBoundedAndHasNoControlCharactersOfTheProcess()
    {
        CrashReport report = CreateReport();
        report.Name = "a\nsignal b\u001b[2J\u2028signal c";
        report.CommandLine = new string('x', 10_000);
        report.Core = ElfCoreSummary.Read(new MemoryStream(BuildCore(x64: true, path: "/tmp/" + new string('y', 3000) + "\n", files: 200)));
        string text = report.Format();
        Assert.IsLessThanOrEqualTo(CrashReport.MaxLength, text.Length);
        Assert.IsFalse(text.Contains('\u001b') || text.Contains('\u2028'));
        Assert.AreEqual(1, text.Split('\n').Count(static line => line.StartsWith("signal", StringComparison.Ordinal)));
        Assert.IsFalse(report.Summarize().Any(char.IsControl));
    }

    [TestMethod]
    [DataRow("/melody/melody.demo-0a1b2c3d", "melody.demo")]
    [DataRow("/melody/build-worker-0a1b2c3d/nested", "build-worker")]
    [DataRow("/melody/short-name", null)]
    [DataRow("/melody/melody.demo-ghijklmn", null)]
    [DataRow("/melody/-12345678", null)]
    [DataRow("/", null)]
    [DataRow("/other/melody/melody.demo-0a1b2c3d", null)]
    [DataRow("/melody/system/melody.clock", "melody.clock")]
    [DataRow("/melody/system/melody.clock-1/nested", "melody.clock-1")]
    [DataRow("/melody/system", null)]
    [DataRow("/melody/system/", null)]
    [DataRow("/melody/system/../x", null)]
    [DataRow("/melody/system/melody.clock (deleted)", null)]
    [DataRow("/melody-last/melody.log-7", "melody.log")]
    [DataRow("/melody-last/melody.log-0a1b2c3d/nested", "melody.log")]
    [DataRow("/melody-last/melody.log", null)]
    [DataRow("/melody-last/melody.log-", null)]
    [DataRow("/melody-last/-7", null)]
    [DataRow("", null)]
    public void Component_ComesFromTheGroup(string group, string? expected) =>
        Assert.AreEqual(expected, CrashMachine.ParseComponent(group));

    [TestMethod]
    public void Store_KeepsTheNewestReportsOfEachComponent()
    {
        var store = new CrashReportStore(_root);
        WriteReport("melody.system");
        for (int i = 0; i < CrashReportStore.MaxReportsPerComponent + 3; i++) WriteReport("melody.demo");
        string[] names = [.. store.ListReports().Select(static path => Path.GetFileName(path)!)];
        Assert.HasCount(CrashReportStore.MaxReportsPerComponent + 1, names);
        Assert.AreEqual("000009-melody.demo-123.txt", names[0], "The newest is the first.");
        Assert.AreEqual("000001-melody.system-123.txt", names[^1]);

        for (int i = 0; i < CrashReportStore.MaxReports + 5; i++) WriteReport($"app{i}");
        Assert.HasCount(CrashReportStore.MaxReports, store.ListReports());

        // The numbers go on in another instance, and a name cannot leave the directory.
        Assert.AreEqual("000065-.._.._x-123", new CrashReportStore(_root).Prepare("../../x", 123));

        void WriteReport(string component)
        {
            CrashReport report = CreateReport();
            report.Component = component;
            store.Write(store.Prepare(component, report.Pid), report.Format());
        }
    }

    [TestMethod]
    public void Store_OnlyManagesItsOwnFilesAndKeepsLongComponentsDistinct()
    {
        var store = new CrashReportStore(_root);
        string prefix = new('a', 70);
        foreach (string file in new[] { "other.partial", "123-not-a-report.txt", "9223372036854775807-invalid.txt" })
            File.WriteAllText(Path.Combine(_root, file), "unrelated");
        File.WriteAllText(Path.Combine(_root, "000001-app-1.txt.partial"), "interrupted");
        string first = store.Prepare(prefix + "1", 1);
        Assert.AreEqual($"000001-{prefix}1-1", first);
        Assert.IsFalse(File.Exists(Path.Combine(_root, "000001-app-1.txt.partial")));
        Assert.IsTrue(File.Exists(Path.Combine(_root, "other.partial")));

        store.Write(first, CreateReport().Format());
        for (int i = 0; i < 5; i++) store.Write(store.Prepare(prefix + "2", i), CreateReport().Format());
        Assert.HasCount(6, store.ListReports());
        Assert.AreEqual(first + ".txt", Path.GetFileName(store.ListReports()[^1]));
    }

    [TestMethod]
    public void Store_CleansUpAFailedPublishWithoutReplacingAnExistingReport()
    {
        var store = new CrashReportStore(_root);
        string name = store.Prepare("app", 1);
        string path = Path.Combine(_root, name + ".txt");
        File.WriteAllText(path, "previous");
        Assert.Throws<IOException>(() => store.Write(name, CreateReport().Format()));
        Assert.AreEqual("previous", File.ReadAllText(path));
        Assert.IsFalse(File.Exists(path + ".partial"));
    }

    [TestMethod]
    public void Store_ReplacesAReportOnlyOnRequest()
    {
        var store = new CrashReportStore(_root);
        string first = store.Prepare("app", 1);
        string path = store.Write(first, "one");
        store.Write(store.Prepare("app", 2), "other");
        Assert.AreEqual(path, store.Write(first, "one, and more", replace: true));
        Assert.AreEqual("one, and more", File.ReadAllText(path));
        Assert.HasCount(2, store.ListReports());
        Assert.HasCount(2, Directory.GetFiles(_root));
    }

    [TestMethod]
    public void Store_RefusesALinkInPlaceOfThePrivateDirectory()
    {
        RequireLinux();
        string target = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        string link = Path.Combine(_root, "crash");
        Directory.CreateSymbolicLink(link, target);
        var store = new CrashReportStore(link);
        Assert.Throws<UnauthorizedAccessException>(() => store.Prepare("app", 1));
        Assert.IsEmpty(Directory.GetFiles(target));
    }

    [TestMethod]
    public void RateLimit_IsForARollingMinute_AlsoWhenTheTableIsFull()
    {
        var limit = new CrashRateLimit();
        Assert.IsTrue(limit.TryCount("app", 0));
        for (int i = 0; i < 4; i++) Assert.IsTrue(limit.TryCount("app", 59_000));
        Assert.IsFalse(limit.TryCount("app", 59_999));
        Assert.IsTrue(limit.TryCount("app", 60_000));
        Assert.IsFalse(limit.TryCount("app", 60_001));
        for (int i = 0; i < 300; i++) _ = limit.TryCount($"other{i}", 60_001);
        Assert.IsFalse(limit.TryCount("app", 60_002));
        Assert.IsTrue(limit.TryCount("new", 120_002));
    }

    private static void RequireLinux()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
    }

    private static CrashReport CreateReport(int signal = SigSegv, int code = 1) => new()
    {
        Component = "melody.demo",
        GenerationId = "gen-1",
        Pid = 123,
        Uid = 65534,
        Name = "dotnet",
        Signal = signal,
        SignalCode = code,
        Time = new DateTimeOffset(2026, 12, 22, 10, 11, 12, TimeSpan.Zero),
        Uptime = TimeSpan.FromSeconds(5),
    };
}
