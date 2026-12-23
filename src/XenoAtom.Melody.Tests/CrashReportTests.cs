// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class CrashReportTests
{
    private const int SigAbrt = 6, SigSegv = 11, SigSys = 31;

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
        report.Name = "a\nsignal b\u001b[2J";
        report.CommandLine = new string('x', 10_000);
        report.Core = ElfCoreSummary.Read(new MemoryStream(BuildCore(x64: true, path: "/tmp/" + new string('y', 3000) + "\n", files: 200)));
        string text = report.Format();
        Assert.IsLessThanOrEqualTo(CrashReport.MaxLength, text.Length);
        Assert.IsFalse(text.Contains('\u001b'));
        Assert.AreEqual(1, text.Split('\n').Count(static line => line.StartsWith("signal", StringComparison.Ordinal)));
        Assert.IsFalse(report.Summarize().Any(char.IsControl));
    }

    [TestMethod]
    [DataRow("0::/melody/melody.demo-0a1b2c3d\n", "melody.demo")]
    [DataRow("0::/melody/build-worker-0a1b2c3d/nested\n", "build-worker")]
    [DataRow("0::/melody/short-name\n", null)]
    [DataRow("0::/melody/melody.demo-ghijklmn\n", null)]
    [DataRow("0::/melody/-12345678\n", null)]
    [DataRow("0::/\n", null)]
    [DataRow("0::/other/melody/melody.demo-0a1b2c3d\n", null)]
    [DataRow("0::/melody/system/melody.clock\n", "melody.clock")]
    [DataRow("0::/melody/system/melody.clock-1/nested\n", "melody.clock-1")]
    [DataRow("0::/melody/system\n", null)]
    [DataRow("0::/melody/system/\n", null)]
    [DataRow("0::/melody/system/../x\n", null)]
    [DataRow("0::/melody/system/melody.clock (deleted)\n", null)]
    [DataRow("0::/melody-last/melody.log-7\n", "melody.log")]
    [DataRow("0::/melody-last/melody.log-0a1b2c3d/nested\n", "melody.log")] // The host of today
    [DataRow("0::/melody-last/melody.log\n", null)]
    [DataRow("0::/melody-last/melody.log-\n", null)]
    [DataRow("0::/melody-last/-7\n", null)]
    [DataRow("", null)]
    public void Component_ComesFromTheCgroup(string cgroup, string? expected) =>
        Assert.AreEqual(expected, CrashReporter.ParseComponent(cgroup));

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
    public void KernelAndProcessReportsDoNotRemoveEachOthersPendingWrites()
    {
        var store = new CrashReportStore(_root);
        string process = store.Prepare("app", 42);
        using var dump = store.CreateDump(process);
        dump.Write("memory"u8);
        string kernel = store.Prepare(KernelCrashLog.Component, 0);
        Assert.AreEqual("000002-kernel-0", kernel);
        Assert.AreEqual(process + ".core.zst", dump.Complete().Name);

        string partial = Path.Combine(_root, kernel + ".txt.partial");
        File.WriteAllText(partial, "writing");
        Assert.AreEqual("000003-app-43", store.Prepare("app", 43));
        Assert.IsTrue(File.Exists(partial));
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
    public void Store_KeepsTwoDumpsAndRemovesInterruptedWrites()
    {
        var store = new CrashReportStore(_root);
        File.WriteAllText(Path.Combine(_root, "000007-app-1.core.zst.partial"), "interrupted");
        for (int i = 0; i < 4; i++)
        {
            string name = store.Prepare("app", i);
            using CrashDumpFile dump = store.CreateDump(name);
            dump.Write("memory"u8);
            Assert.AreEqual(name + ".core.zst", dump.Complete().Name);
            store.Write(name, CreateReport().Format());
        }

        using (store.CreateDump(store.Prepare("app", 5)))
        {
            // Never completed.
        }

        string[] files = [.. Directory.EnumerateFiles(_root).Select(static path => Path.GetFileName(path)!).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual(
            new[] { "000001-app-0.txt", "000002-app-1.txt", "000003-app-2.txt", "000004-app-3.core.zst", "000004-app-3.txt" }, files,
            "A new dump makes room first, also when it is then discarded.");
    }

    [TestMethod]
    public void Store_NeverExceedsItsCompressedByteBudget()
    {
        var store = new CrashReportStore(_root);
        string name = store.Prepare("app", 1);
        using var dump = store.CreateDump(name, maxBytes: 4096);
        byte[] data = new byte[2048];
        new Random(23).NextBytes(data);
        dump.Write(data);
        dump.Write(data.AsSpan(0, 1000));
        new Random(24).NextBytes(data);
        dump.Write(data);
        Assert.IsTrue(dump.IsFull);
        Assert.IsLessThanOrEqualTo(4096L, dump.Complete().Bytes);
    }

    [TestMethod]
    public void Store_DoesNotPublishAnEmptyDumpWhenThereIsNoSpace()
    {
        var store = new CrashReportStore(_root);
        string name = store.Prepare("app", 1);
        using (var dump = store.CreateDump(name, maxBytes: 0))
        {
            dump.Write("memory"u8);
            Assert.IsTrue(dump.IsFull);
            Assert.Throws<IOException>(() => dump.Complete());
        }

        Assert.IsEmpty(Directory.GetFiles(_root));
        store.Write(name, CreateReport().Format());
        Assert.HasCount(1, store.ListReports());
    }

    [TestMethod]
    public void BootConfig_EnablesFullDumpsOnlyOnRequest()
    {
        Assert.IsFalse(BootConfig.Parse("melody.mode=dev").CrashDumpsEnabled);
        Assert.IsTrue(BootConfig.Parse("melody.crash_dumps=1").CrashDumpsEnabled);
        Assert.IsFalse(BootConfig.Parse("melody.crash_dumps").CrashDumpsEnabled);
        Assert.IsFalse(BootConfig.Parse("melody.crash_dumps=0").CrashDumpsEnabled);
    }

    [TestMethod]
    public void Reporter_ReportsWithoutReadingTheMemory()
    {
        RequireLinux();
        using var kernel = new FakeKernel(BuildCore(x64: true, memoryBytes: 64 * 1024 * 1024));
        using var logs = new TestLog();
        using var reporter = new CrashReporter() { DirectoryOverride = _root, RunDirectory = Path.Combine(_root, "run") };
        reporter.Receive(kernel.Server, CreateReport());
        Assert.AreEqual(CoreDumpMode.Kernel, kernel.WaitForEnd());
        Assert.IsLessThan(4 * 1024 * 1024, kernel.Sent, "The process does not wait for the transfer of its memory.");

        string path = Directory.EnumerateFiles(_root).Single();
        StringAssert.Contains(File.ReadAllText(path), "libtest.so+0x3234");
        StringAssert.Contains(SystemLog.FormatRecent(), path);
        StringAssert.Contains(reporter.Describe(), "melody.demo");
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));
        }
    }

    [TestMethod]
    public void Reporter_ClosesTheSocketBeforePublishingTheReport()
    {
        RequireLinux();
        using var kernel = new FakeKernel(BuildCore(x64: true));
        using var reporter = new CrashReporter() { DirectoryOverride = _root };
        bool closedBeforePublish = false;
        using var connection = OwnedFd.CreateForTesting(kernel.Server.DangerousGetRawFd(), _ =>
        {
            kernel.Server.Dispose();
            closedBeforePublish = !Directory.EnumerateFiles(_root).Any();
            return 0;
        });
        reporter.Receive(connection, CreateReport());
        Assert.IsTrue(closedBeforePublish);
        Assert.HasCount(1, Directory.GetFiles(_root, "*.txt"));
    }

    [TestMethod]
    public void Reporter_KeepsAFullDumpAndCutsItAtTheLimit()
    {
        RequireLinux();
        byte[] core = BuildCore(x64: true, memoryBytes: 8 * 1024 * 1024);
        using var reporter = new CrashReporter(fullDumps: true) { DirectoryOverride = _root };
        using (var kernel = new FakeKernel(core))
        {
            reporter.Receive(kernel.Server, CreateReport());
            Assert.AreEqual(CoreDumpMode.Kernel, kernel.WaitForEnd());
        }

        CollectionAssert.AreEqual(core, Decompress("000001-melody.demo-123.core.zst"));
        StringAssert.Contains(File.ReadAllText(Path.Combine(_root, "000001-melody.demo-123.txt")), $"for {core.Length} bytes of core dump");

        reporter.MaxDumpBytes = 1024 * 1024;
        using (var kernel = new FakeKernel(core))
        {
            reporter.Receive(kernel.Server, CreateReport());
            kernel.WaitForEnd();
        }

        byte[] cut = Decompress("000002-melody.demo-123.core.zst");
        Assert.IsLessThan(core.Length, cut.Length);
        CollectionAssert.AreEqual(core[..cut.Length], cut);
        Assert.IsGreaterThan(NotesOffset, cut.Length);
        Assert.IsLessThanOrEqualTo(reporter.MaxDumpBytes, new FileInfo(Path.Combine(_root, "000002-melody.demo-123.core.zst")).Length);
        string report = File.ReadAllText(Path.Combine(_root, "000002-melody.demo-123.txt"));
        StringAssert.Contains(report, "size limit");
        StringAssert.Contains(report, $"for {cut.Length} bytes of core dump");
        StringAssert.Contains(report, "libtest.so+0x3234");

        byte[] Decompress(string name)
        {
            using var file = File.OpenRead(Path.Combine(_root, name));
            using var stream = new ZstandardStream(file, CompressionMode.Decompress);
            var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    [TestMethod]
    public void Reporter_MarksAnEarlyEndOfMemoryAndKeepsThePrefix()
    {
        RequireLinux();
        using var reporter = new CrashReporter(fullDumps: true) { DirectoryOverride = _root };
        byte[] cut = BuildCore(x64: true)[..^32];
        using var kernel = new FakeKernel(cut);
        reporter.Receive(kernel.Server, CreateReport());
        string text = File.ReadAllText(Directory.GetFiles(_root, "*.txt").Single());
        StringAssert.Contains(text, "incomplete");
        StringAssert.Contains(text, "libtest.so+0x3234");
        StringAssert.Contains(text, $"for {cut.Length} bytes of core dump");
    }

    [TestMethod]
    public void Reporter_WritesTheNotesEvenWhenTheDumpFileCannotBeCreated()
    {
        RequireLinux();
        using var reporter = new CrashReporter(fullDumps: true) { DirectoryOverride = _root };
        Directory.CreateDirectory(Path.Combine(_root, "000001-melody.demo-123.core.zst.partial"));
        using var kernel = new FakeKernel(BuildCore(x64: true));
        reporter.Receive(kernel.Server, CreateReport());
        string text = File.ReadAllText(Directory.GetFiles(_root, "*.txt").Single());
        StringAssert.Contains(text, "not kept");
        StringAssert.Contains(text, "libtest.so+0x3234");
        Assert.IsEmpty(Directory.GetFiles(_root, "*.zst"));
    }

    [TestMethod]
    public void Reporter_UsesVolatileStorageIfTheDiskDirectoryIsBlocked()
    {
        RequireLinux();
        string blocked = Path.Combine(_root, "crash");
        File.WriteAllText(blocked, "keep");
        using var logs = new TestLog();
        using var reporter = new CrashReporter(fullDumps: true) { DirectoryOverride = blocked, RunDirectory = _root };
        using var kernel = new FakeKernel(BuildCore(x64: true));
        reporter.Receive(kernel.Server, CreateReport());
        Assert.AreEqual("keep", File.ReadAllText(blocked));
        StringAssert.Contains(File.ReadAllText(Directory.GetFiles(_root, "*.txt").Single()), "libtest.so+0x3234");
        StringAssert.Contains(SystemLog.FormatRecent(), "The report cannot be written");
        Assert.IsEmpty(Directory.GetFiles(_root, "*.zst"));
    }

    [TestMethod]
    public void Reporter_UsesTheDumpDeadlineAndKeepsItsNotes()
    {
        RequireLinux();
        using var reporter = new CrashReporter(fullDumps: true)
        {
            DirectoryOverride = _root, DumpTimeout = TimeSpan.FromMilliseconds(250),
        };
        using var kernel = new FakeKernel(BuildCore(x64: false), keepOpen: true);
        reporter.Receive(kernel.Server, CreateReport());
        string text = File.ReadAllText(Directory.GetFiles(_root, "*.txt").Single());
        StringAssert.Contains(text, "time limit");
        StringAssert.Contains(text, "registers (aarch64)");
        Assert.HasCount(1, Directory.GetFiles(_root, "*.zst"));
    }

    [TestMethod]
    public void Reporter_KeepsAReportWhenTheProcessIsKilledOrStuck()
    {
        RequireLinux();
        using var reporter = new CrashReporter() { DirectoryOverride = _root, ReportTimeout = TimeSpan.FromMilliseconds(200) };
        using (var killed = new FakeKernel(core: null))
        {
            reporter.Receive(killed.Server, CreateReport());
        }

        using (var refused = new FakeKernel(BuildCore(x64: true), mark: CoreDumpMark.Conflicting))
        {
            reporter.Receive(refused.Server, CreateReport());
        }

        using (var stuck = new FakeKernel(BuildCore(x64: true)[..200], keepOpen: true))
        {
            reporter.Receive(stuck.Server, CreateReport());
        }

        string[] reports = [.. Directory.EnumerateFiles(_root).Order(StringComparer.Ordinal).Select(File.ReadAllText)];
        Assert.HasCount(3, reports);
        StringAssert.Contains(reports[0], "The process ended before its core dump.");
        StringAssert.Contains(reports[1], "Conflicting");
        StringAssert.Contains(reports[2], "time limit");
        foreach (string report in reports) StringAssert.Contains(report, "SIGSEGV");
    }

    [TestMethod]
    public void Reporter_RejectsTheDumpsOfAComponentThatKeepsCrashing()
    {
        RequireLinux();
        using var logs = new TestLog();
        using var reporter = new CrashReporter() { DirectoryOverride = _root };
        var modes = new List<CoreDumpMode>();
        for (int i = 0; i < 8; i++) modes.Add(Crash("melody.demo"));
        modes.Add(Crash("melody.system"));
        CollectionAssert.AreEqual(
            Enumerable.Repeat(CoreDumpMode.Kernel, 5).Concat(Enumerable.Repeat(CoreDumpMode.Reject, 3)).Append(CoreDumpMode.Kernel).ToArray(),
            modes, "Another component still gets its report.");
        Assert.HasCount(6, Directory.GetFiles(_root));
        Assert.AreEqual(1, logs.Entries.Count(static e => e.Message.Contains("keeps crashing", StringComparison.Ordinal)));

        CoreDumpMode Crash(string component)
        {
            // A later kernel can send a larger request.
            using var kernel = new FakeKernel(BuildCore(x64: true), requestBytes: 24);
            CrashReport report = CreateReport();
            report.Component = component;
            reporter.Receive(kernel.Server, report);
            return kernel.WaitForEnd();
        }
    }

    [TestMethod]
    public void Reporter_EnforcesARollingMinuteEvenWhenTheHistoryIsFull()
    {
        using var reporter = new CrashReporter();
        Assert.IsTrue(reporter.TryCount("app", 0));
        for (int i = 0; i < 4; i++) Assert.IsTrue(reporter.TryCount("app", 59_000));
        Assert.IsFalse(reporter.TryCount("app", 59_999));
        Assert.IsTrue(reporter.TryCount("app", 60_000));
        Assert.IsFalse(reporter.TryCount("app", 60_001));
        for (int i = 0; i < 300; i++) _ = reporter.TryCount($"other{i}", 60_001);
        Assert.IsFalse(reporter.TryCount("app", 60_002));
        Assert.IsTrue(reporter.TryCount("new", 120_002));
    }

    [TestMethod]
    public void Reporter_DoesNotDeleteAnExistingFileToBindItsSocket()
    {
        RequireLinux();
        using var reporter = new CrashReporter();
        string path = Path.Combine(_root, "coredump.sock");
        File.WriteAllText(path, "keep");
        Assert.Throws<LinuxException>(() => reporter.Listen(path));
        Assert.AreEqual("keep", File.ReadAllText(path));
    }

    [TestMethod]
    public void Reporter_RefusesAProcessThatDidNotCrash()
    {
        RequireLinux();
        using var logs = new TestLog();
        using var reporter = new CrashReporter() { DirectoryOverride = Path.Combine(_root, "reports") };
        string path = Path.Combine(_root, "coredump.sock");
        reporter.Listen(path);
        Assert.ThrowsExactly<InvalidOperationException>(() => reporter.Listen(path));
        for (int i = 0; i < 2; i++)
        {
            using OwnedFd client = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec).ThrowIfError();
            using FdLease lease = client.Borrow();
            UnixSocket.Connect(lease.Fd, Encoding.UTF8.GetBytes(path)).ThrowIfError();
            using OwnedFd peer = UnixSocket.GetPeerPidFd(lease.Fd).ThrowIfError();
            using FdLease peerLease = peer.Borrow();
            var info = PidFd.GetInfo(peerLease.Fd, PidFdInfoMask.CoreDump);
            if (info.IsError || (info.Value.Mask & PidFdInfoMask.CoreDump) == 0) Assert.Inconclusive("Requires PIDFD_INFO_COREDUMP (Linux 6.16).");
            Assert.AreEqual((uint)Environment.ProcessId, info.Value.Pid);

            Assert.AreEqual(0, LinuxIO.Read(lease.Fd, new byte[16]).ThrowIfError(), "The connection is closed without a message.");
        }

        Assert.IsFalse(Directory.Exists(Path.Combine(_root, "reports")));
        Assert.AreEqual(2, logs.Entries.Count(static e => e.Message.Contains("did not crash", StringComparison.Ordinal)));
        reporter.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => reporter.Listen(path));
    }

    [TestMethod]
    public void Reporter_RecoveryBoundsTheReportReadFromDisk()
    {
        using var reporter = new CrashReporter() { DirectoryOverride = _root, RunDirectory = Path.Combine(_root, "run") };
        string path = Path.Combine(_root, "000001-app-1.txt");
        File.WriteAllText(path, new string('x', CrashReport.MaxLength) + "trailing bytes");
        string description = reporter.Describe();
        StringAssert.Contains(description, path);
        Assert.IsFalse(description.Contains("trailing bytes", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Reporter_DoesNotTakeMemoryOrAPlainDirectoryForADisk()
    {
        RequireLinux();
        Assert.IsFalse(CrashReporter.IsDiskMount("/proc"));
        Assert.IsFalse(CrashReporter.IsDiskMount(_root));
        Assert.IsFalse(CrashReporter.IsDiskMount(_root + "/missing"));
    }

    [TestMethod]
    public void Reporter_DiscardsProcDataWhenTheOriginalPeerWasReaped()
    {
        RequireLinux();
        using var child = LinuxSpawn.Spawn(new SpawnOptions { ExecutablePath = "/bin/true", Arguments = ["/bin/true"] });
        Assert.IsNotNull(child.PidFd, $"Spawn failed: {child.Error}");
        using FdLease lease = child.PidFd.Borrow();
        PidFd.WaitId(lease.Fd).ThrowIfError("waitid");
        Assert.IsTrue(PidFd.GetInfo(lease.Fd, PidFdInfoMask.Pid).IsError);
        CrashReport report = CreateReport();
        report.Threads = "1";
        report.CommandLine = "another process";
        report.ResidentMemory = "2 kB";
        CrashReporter.ValidateProcess(report, lease.Fd);
        Assert.AreEqual(CrashReport.UnknownComponent, report.Component);
        Assert.IsNull(report.Name);
        Assert.IsNull(report.CommandLine);
        Assert.IsNull(report.Threads);
        Assert.IsNull(report.ResidentMemory);
        Assert.IsNull(report.GenerationId);
    }

    [TestMethod]
    public void Reporter_ReadsTheProcessFromProc()
    {
        RequireLinux();
        CrashReport report = CreateReport();
        CrashReporter.ReadProcess(report, "/proc/self");
        Assert.AreEqual(File.ReadAllText("/proc/self/comm").Trim(), report.Name);
        Assert.IsFalse(string.IsNullOrEmpty(report.CommandLine));
        Assert.IsGreaterThan(1, int.Parse(report.Threads!));
        StringAssert.EndsWith(report.ResidentMemory, "kB");

        report = CreateReport();
        report.Component = CrashReport.UnknownComponent;
        report.Name = null;
        CrashReporter.ReadProcess(report, "/proc/0");
        Assert.AreEqual(CrashReport.UnknownComponent, report.Component);
        Assert.IsNull(report.Name);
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

    private const int NotesOffset = 64 + 2 * 56;

    // Little-endian NT_FILE type followed by the padded note name.
    private static int FileNoteOffset(byte[] core) => core.AsSpan().IndexOf("ELIFCORE\0"u8) + 12;

    /// <summary>Builds a core dump as <c>elf_core_dump</c> of fs/binfmt_elf.c writes it: two threads, and the notes of the process after the first.</summary>
    private static byte[] BuildCore(bool x64, int memoryBytes = 4096, string path = "/usr/lib/libtest.so", int files = 1, ulong? fileCount = null)
    {
        var notes = new MemoryStream();
        WriteNote(1, ThreadStatus(130, 0x7000_0000_1234));
        WriteNote(3, new byte[136]);
        byte[] signal = new byte[128];
        BinaryPrimitives.WriteInt32LittleEndian(signal, SigSegv);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(16), 16);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(20), 1);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(24), 77);
        WriteNote(0x53494749, signal);
        WriteNote(6, new byte[320]);

        var list = new MemoryStream();
        WriteWords(list, fileCount ?? (ulong)files, 4096);
        for (int i = 0; i < files; i++) WriteWords(list, 0x7000_0000_1000 + (ulong)i * 0x1000, 0x7000_0000_2000 + (ulong)i * 0x1000, 3);
        for (int i = 0; i < files; i++) list.Write(Encoding.UTF8.GetBytes((i == 0 ? path : path + i) + "\0"));
        WriteNote(0x46494C45, list.ToArray());
        WriteNote(2, new byte[512]);
        WriteNote(1, ThreadStatus(123, 0x1111));

        byte[] core = new byte[NotesOffset + (int)notes.Length + memoryBytes];
        new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 }.CopyTo(core, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(16), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(18), (ushort)(x64 ? 62 : 183));
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(52), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(56), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(64), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 8), NotesOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 32), (ulong)notes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(64 + 56), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 56 + 8), (ulong)(NotesOffset + notes.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 56 + 32), (ulong)memoryBytes);
        notes.ToArray().CopyTo(core, NotesOffset);
        new Random(1).NextBytes(core.AsSpan(NotesOffset + (int)notes.Length));
        return core;

        byte[] ThreadStatus(int threadId, ulong programCounter)
        {
            byte[] status = new byte[x64 ? 336 : 392];
            BinaryPrimitives.WriteInt32LittleEndian(status.AsSpan(32), threadId);
            BinaryPrimitives.WriteUInt64LittleEndian(status.AsSpan(112 + (x64 ? 16 : 32) * 8), programCounter);
            return status;
        }

        void WriteNote(uint type, byte[] data)
        {
            Span<byte> header = stackalloc byte[20];
            header.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header, 5);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header[8..], type);
            "CORE"u8.CopyTo(header[12..]);
            notes.Write(header);
            notes.Write(data);
            notes.Write(new byte[(4 - data.Length % 4) % 4]);
        }

        static void WriteWords(Stream stream, params ReadOnlySpan<ulong> words) => stream.Write(MemoryMarshal.AsBytes(words));
    }

    /// <summary>
    /// The side of the kernel in the protocol of <c>coredump_sock_request</c>, fs/coredump.c. A test process cannot name its own
    /// socket to the kernel: <c>kernel.core_pattern</c> is global, and only the first mount namespace can set a socket.
    /// </summary>
    private sealed class FakeKernel : IDisposable
    {
        private readonly OwnedFd _socket;
        private readonly Task<CoreDumpMode> _run;

        internal FakeKernel(byte[]? core, int requestBytes = 16, CoreDumpMark mark = CoreDumpMark.Accepted, bool keepOpen = false)
        {
            (_socket, Server) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec).ThrowIfError();
            using (FdLease server = Server.Borrow())
            {
                LinuxIO.Fcntl(server.Fd, FcntlCommand.SetFl, (int)SocketType.NonBlocking).ThrowIfError();
            }

            _run = Task.Run(() => Run(core, requestBytes, mark, keepOpen));
        }

        internal OwnedFd Server { get; }

        internal int Sent { get; private set; }

        /// <summary>Waits until the kernel side is done, and returns the mode the server asked for.</summary>
        internal CoreDumpMode WaitForEnd()
        {
            Assert.IsTrue(_run.Wait(TimeSpan.FromSeconds(10)));
            return _run.Result;
        }

        private CoreDumpMode Run(byte[]? core, int requestBytes, CoreDumpMark mark, bool keepOpen)
        {
            using FdLease lease = _socket.Borrow();
            if (core is null)
            {
                UnixSocket.Shutdown(lease.Fd, ShutdownHow.ReadWrite).ThrowIfError();
                return CoreDumpMode.None;
            }

            byte[] request = new byte[requestBytes];
            BinaryPrimitives.WriteInt32LittleEndian(request, requestBytes);
            BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), 16);
            request[8] = 0xF;
            UnixSocket.SendMsg(lease.Fd, request).ThrowIfError();

            byte[] ack = new byte[16];
            Assert.AreEqual(16, LinuxIO.Read(lease.Fd, ack).ThrowIfError());
            Assert.AreEqual(16, BinaryPrimitives.ReadInt32LittleEndian(ack));
            Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(ack.AsSpan(4)));
            var mode = (CoreDumpMode)BinaryPrimitives.ReadUInt64LittleEndian(ack.AsSpan(8));
            UnixSocket.SendMsg(lease.Fd, BitConverter.GetBytes((uint)mark)).ThrowIfError();
            if (mode == CoreDumpMode.Kernel && mark == CoreDumpMark.Accepted)
            {
                while (Sent < core.Length)
                {
                    var sent = UnixSocket.SendMsg(lease.Fd, core.AsSpan(Sent, Math.Min(4096, core.Length - Sent)));
                    if (sent.IsError) break; // The server closed the connection.
                    Sent += sent.Value;
                }
            }

            if (!keepOpen) _ = UnixSocket.Shutdown(lease.Fd, ShutdownHow.Write);
            return mode;
        }

        public void Dispose()
        {
            _ = _run.Wait(TimeSpan.FromSeconds(10));
            _socket.Dispose();
            Server.Dispose();
        }
    }
}
