// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class LandlockDenialLogTests
{
    private const string Denial = "app-7 [000] ..... 1.0: landlock_deny_access_fs: domain=1 blockers=resolve_unix path=/run/a.sock";

    [TestMethod]
    public void OptionalTracingRejectsNullLoggerAndReportsUnsupportedHostsWithoutLoadingTheShim()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => LandlockDenialLog.TryStart(null!));
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.AreEqual(LinuxError.OperationNotSupported, LandlockDenialLog.TryStart(new BoundedRingLogger()).Error);
    }

    [TestMethod]
    public void DenialsAreLoggedExceptTheNamesThatDotNetGivesToItsThreads()
    {
        using OwnedFd trace = RequireTracefs();
        var logger = new BoundedRingLogger();
        using var log = LandlockDenialLog.TryStart(logger, $"melody-test-{Guid.NewGuid():N}").ThrowIfError();
        string name = $"/proc/{Environment.ProcessId}/task/{Environment.ProcessId}/comm";
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var attr = new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ReadFile | LandlockAccessFs.WriteFile };
                using OwnedFd ruleset = Landlock.CreateRuleset(in attr).ThrowIfError();
                using FdLease lease = ruleset.Borrow();
                LinuxProcess.SetNoNewPrivs().ThrowIfError();
                Landlock.RestrictSelf(lease.Fd).ThrowIfError();
                AssertRefused(name, OpenFlags.WriteOnly);
                AssertRefused(name, OpenFlags.ReadOnly);
                AssertRefused("/proc/sys/kernel/hostname", OpenFlags.WriteOnly);
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
        log.Poll();

        string[] denials = logger.GetRecentEntries().Select(e => e.Message).Where(m => m.Contains("landlock_deny_access_fs")).ToArray();
        Assert.AreEqual(2, denials.Length, string.Join('\n', denials));
        StringAssert.Contains(denials[0], "blockers=read_file ");
        StringAssert.EndsWith(denials[0], $"path={name}");
        StringAssert.Contains(denials[1], "blockers=write_file ");
        StringAssert.EndsWith(denials[1], "path=/proc/sys/kernel/hostname");

        static void AssertRefused(string path, OpenFlags flags) => Assert.AreEqual(LinuxError.PermissionDenied,
            LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.ASCII.GetBytes(path), OpenHow.Create(flags | OpenFlags.CloExec)).Error, path);
    }

    private static OwnedFd RequireTracefs()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || !Landlock.ProbeAbiVersion().TryGetValue(out int abi) || abi < 11)
            Assert.Inconclusive("Requires Linux 7.3 tracepoints.");

        var mount = LandlockDenialLog.MountTracefs();
        if (mount.Error == LinuxError.OperationNotPermitted) Assert.Inconclusive("Requires CAP_SYS_ADMIN.");
        return mount.ThrowIfError();
    }

    [TestMethod]
    public void TraceInstanceIsRecreatedAfterAnInterruptedRunAndRemovedOnDispose()
    {
        using OwnedFd trace = RequireTracefs();
        using var lease = trace.Borrow();
        string name = $"melody-test-{Guid.NewGuid():N}";
        byte[] path = Encoding.ASCII.GetBytes($"instances/{name}");
        byte[] control = Encoding.ASCII.GetBytes($"instances/{name}/tracing_on");
        LinuxFs.MkdirAt(lease.Fd, path, 0x1C0).ThrowIfError();
        try
        {
            // Leave an instance with tracing disabled, as if its previous owner had died.
            using (var file = LinuxFs.OpenAt2(lease.Fd, control, OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec)).ThrowIfError())
            using (var writer = file.Borrow())
                LinuxIO.Write(writer.Fd, "0"u8).ThrowIfError();

            var logger = new BoundedRingLogger();
            using (var log = LandlockDenialLog.TryStart(logger, name).ThrowIfError())
            {
                log.Poll();
                using (var file = LinuxFs.OpenAt2(lease.Fd, control, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError())
                using (var reader = file.Borrow())
                {
                    Span<byte> value = stackalloc byte[8];
                    Assert.IsTrue(LinuxIO.Read(reader.Fd, value).ThrowIfError() > 0);
                    Assert.AreEqual((byte)'1', value[0]);
                }

                // Only the active reader should still hold the instance.
                var duplicate = LandlockDenialLog.TryStart(logger, name);
                if (duplicate.IsSuccess) duplicate.Value.Dispose();
                Assert.AreEqual(LinuxError.Busy, duplicate.Error);
            }

            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory,
                LinuxFs.Statx(lease.Fd, path, StatxAtFlags.None, StatxMask.Type, out _).Error);
        }
        finally
        {
            _ = LinuxFs.UnlinkAt(lease.Fd, path, UnlinkAtFlags.RemoveDir);
        }
    }

    [TestMethod]
    public void LinesAreLoggedOnceComplete_DenialsAsWarnings()
    {
        var logger = new BoundedRingLogger();
        using var log = new LandlockDenialLog(logger);
        log.Process("shim-7 [000] ..... 0.9: landlock_enforce_domain: domain=1\n  "u8, 0);
        log.Process(Encoding.UTF8.GetBytes(Denial[..40]), 0);
        Assert.AreEqual(1, logger.Count);
        log.Process(Encoding.UTF8.GetBytes(Denial[40..] + "\n\n"), 0);

        IReadOnlyList<MelodyLogEntry> entries = logger.GetRecentEntries();
        Assert.AreEqual(2, entries.Count);
        Assert.AreEqual(MelodyLogLevel.Info, entries[0].Level);
        Assert.AreEqual(MelodyLogLevel.Warn, entries[1].Level);
        Assert.AreEqual("landlock", entries[1].Category);
        Assert.AreEqual(Denial, entries[1].Message);
    }

    [TestMethod]
    public void ManyDenialsAreCountedInsteadOfFloodingTheLog()
    {
        var logger = new BoundedRingLogger();
        using var log = new LandlockDenialLog(logger);
        byte[] line = Encoding.UTF8.GetBytes(Denial + "\n");
        for (int i = 0; i < LandlockDenialLog.MaxLinesPerSecond + 5; i++)
        {
            log.Process(line, 100);
        }

        Assert.AreEqual(LandlockDenialLog.MaxLinesPerSecond, logger.Count);
        log.ReportSuppressed(1099);
        Assert.AreEqual(LandlockDenialLog.MaxLinesPerSecond, logger.Count);
        log.ReportSuppressed(1100);
        Assert.AreEqual("5 more Landlock event(s) not shown.", logger.GetRecentEntries()[^1].Message);
        log.Process(line, 1100);
        Assert.AreEqual(Denial, logger.GetRecentEntries()[^1].Message);
    }

    [TestMethod]
    public void SummaryCountsAgainstTheNextWindowEvenWhenItWasIdle()
    {
        var logger = new BoundedRingLogger();
        using var log = new LandlockDenialLog(logger);
        byte[] lines = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Denial + "\n", LandlockDenialLog.MaxLinesPerSecond + 1)));
        log.Process(lines, 0);
        log.ReportSuppressed(1000);
        log.Process(lines, 1001);
        Assert.AreEqual(2 * LandlockDenialLog.MaxLinesPerSecond, logger.Count);
        log.ReportSuppressed(2000);
        Assert.AreEqual("2 more Landlock event(s) not shown.", logger.GetRecentEntries()[^1].Message);
    }

    [TestMethod]
    public void SplitUtf8InTheTaskNameIsDecodedOnlyOnce()
    {
        var logger = new BoundedRingLogger();
        using var log = new LandlockDenialLog(logger);
        byte[] line = Encoding.UTF8.GetBytes("é" + Denial + "\n");
        log.Process(line.AsSpan(0, 1), 0);
        log.Process(line.AsSpan(1), 1000);
        Assert.AreEqual("é" + Denial, logger.GetRecentEntries().Single().Message);
    }

    [TestMethod]
    public void AnEndlessLineIsTruncated()
    {
        var logger = new BoundedRingLogger(maxMessageLength: 100_000);
        using var log = new LandlockDenialLog(logger);
        byte[] chunk = new byte[4096];
        chunk.AsSpan().Fill((byte)'a');
        for (int i = 0; i < 10; i++)
        {
            log.Process(chunk, 0);
        }

        log.Process("\n"u8, 0);
        Assert.AreEqual(8192, logger.GetRecentEntries()[0].Message.Length);
    }
}
