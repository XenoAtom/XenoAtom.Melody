// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// Receives the dump of a process from the kernel. The process waits until its report is on the disk, or until <see cref="ReleaseTimeout"/> or <see cref="SystemReleaseTimeout"/>, whatever fails.
/// </summary>
internal sealed class CrashReceiver(CrashMachine machine, CrashStore store, CrashRateLimit limit, TimeProvider time)
{
    /// <summary>The most dumps that are received at the same time, each one on a thread of its own.</summary>
    internal const int MaxCount = 16;

    private static readonly Logger Log = LogManager.GetLogger("crash");

    /// <summary>Gets the time limit for what the kernel sends. A process can have many threads, but the service reads nothing of its memory.</summary>
    internal static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Gets the longest time that a crashed process waits. It is less than the 10 seconds after which System kills a process that it has aborted: the report is then still that of the crash.
    /// </summary>
    internal static TimeSpan ReleaseTimeout { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Gets the longest time that System waits after its dump was read. When System ends, the kernel kills this service too, and a report that still waits for the disk is lost. PID 1 would end
    /// a System that is silent for 30 seconds.
    /// </summary>
    internal static TimeSpan SystemReleaseTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Receives a dump on a new thread.</summary>
    /// <param name="connection">The connection of the kernel. The receiver closes it in every case.</param>
    /// <returns>A task that ends with the thread. It never fails.</returns>
    internal Task Start(OwnedFd connection)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            // Not a background thread: the process ends only when the report is stored, also when System has just gone.
            new Thread(() =>
            {
                Receive(connection);
                ended.SetResult();
            }) { Name = "crash dump" }.Start();
        }
        catch (Exception exception) when (exception is OutOfMemoryException or ThreadStartException)
        {
            connection.Dispose();
            Log.Error($"A crash gets no report: {exception.Message}");
            ended.SetResult();
        }

        return ended.Task;
    }

    private void Receive(OwnedFd connection)
    {
        long start = Stopwatch.GetTimestamp();
        // It works while this thread waits for the disk, because nobody borrows the connection then.
        using var release = new Timer(static state =>
        {
            ((OwnedFd)state!).Dispose();
            Log.Warn("A crash report takes too long. The crashed process no longer waits for it.");
        }, connection, ReleaseTimeout, Timeout.InfiniteTimeSpan);
        try
        {
            using (connection)
            {
                if (ReadDump(connection, start) is not { } report) return;
                if (report.Component == KernelMessage.SystemComponent) release.Change(SystemReleaseTimeout, Timeout.InfiniteTimeSpan);
                CrashRecord record = CreateRecord(report, machine.BootId);
                string id = store.Add(record, report.Format(), keepUnsaved: true)!.Id;
                Log.Error($"{report.Summarize()} Report: {id}");
            }
        }
        catch (Exception exception)
        {
            // Nothing about one crash may end the service, which receives the others.
            Log.Error($"A crash gets no report: {exception.Message}");
        }
    }

    internal static CrashRecord CreateRecord(CrashReport report, Guid boot) =>
        new(report.Time, boot, report.Component, report.Pid, report.Signal == 0 ? RuntimeReport.UnknownSignal : CrashReport.GetSignalName(report.Signal) ?? $"signal {report.Signal}", CrashParts.Dump);

    /// <summary>Reads the notes of a dump.</summary>
    /// <param name="report">Gets what they tell about the process, and why a part is missing.</param>
    /// <param name="stream">The dump.</param>
    internal static void ReadNotes(CrashReport report, Stream stream)
    {
        try
        {
            ElfCoreSummary core = ElfCoreSummary.Read(stream);
            report.Core = core;
            report.Name = core.Name;
            report.CommandLine = core.Arguments;
            report.Threads = $"{core.CountThreads(stream)}";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or LinuxException or TimeoutException)
        {
            report.Incomplete = exception.Message;
        }
    }

    /// <summary>Reads what the kernel tells, and gives the connection back to the timer.</summary>
    /// <returns>The report, or <see langword="null"/> if there is none.</returns>
    private CrashReport? ReadDump(OwnedFd connection, long start)
    {
        using FdLease socket = connection.Borrow();
        CrashReport? report = machine.ReadPeer(socket.Fd);
        if (report is null) return null;

        // Its .NET report has counted already.
        bool isAllowed = store.HasOtherPart(CreateRecord(report, machine.BootId)) || limit.TryCount(report.Component, GetMilliseconds(time));
        using var stream = new CoreDumpStream(socket.Fd, start, ReadTimeout);
        try
        {
            stream.Accept(isAllowed ? CoreDumpMode.Kernel | CoreDumpMode.Wait : CoreDumpMode.Reject);
        }
        catch (Exception exception) when (exception is IOException or LinuxException or TimeoutException)
        {
            report.Incomplete = exception.Message;
        }

        if (!isAllowed) return null;
        if (report.Incomplete is null) ReadNotes(report, stream);
        return report;
    }

    /// <summary>Gets a time that never goes back.</summary>
    internal static long GetMilliseconds(TimeProvider time) => (long)time.GetElapsedTime(0).TotalMilliseconds;
}
