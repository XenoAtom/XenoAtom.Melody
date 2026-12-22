// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class LandlockDenialLogTests
{
    private const string Denial = "app-7 [000] ..... 1.0: landlock_deny_access_fs: domain=1 blockers=resolve_unix path=/run/a.sock";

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
