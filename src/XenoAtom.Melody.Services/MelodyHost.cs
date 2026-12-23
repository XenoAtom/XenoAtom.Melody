// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services;

/// <summary>Runs a service in its process. It is the only line of <c>Program.cs</c>: <c>return await MelodyHost.RunAsync&lt;ClockService&gt;(args);</c></summary>
public static class MelodyHost
{
    /// <summary>The descriptor over which System and the process of a service talk, with the contracts in <c>XenoAtom.Melody.Services.Control</c>.</summary>
    public const int ControlFd = 3;

    /// <summary>The time for a service to end by itself after System is gone. More than one second, because a connection whose other side does not read needs that to close.</summary>
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Runs a service until System stops it.</summary>
    /// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
    /// <param name="args">The arguments of the program. No argument has a meaning yet.</param>
    /// <returns>The exit code: 0 after a stop, 1 after a failure, whose reason is in the log, and 2 when the program was not started by System.</returns>
    /// <remarks>It uses the calling thread until the end. The service runs on a <see cref="ServiceLoop"/>.</remarks>
    public static Task<int> RunAsync<T>(string[] args) where T : class
    {
        ArgumentNullException.ThrowIfNull(args);
        return Task.FromResult(Run(MelodyServiceInfo<T>.Info));
    }

    private static int Run(MelodyServiceInfo service)
    {
        if (TakeControlSocket() is not { } socket)
        {
            Console.Error.WriteLine($"This is the service '{service.Id}' of Melody. It does not run on its own: System starts it on a machine. To try it here, run its tests with 'dotnet test'.");
            return 2;
        }

        SystemLog.Start(Console.Out, service: LogServiceWriter.FromEnvironment());
        using FdPin pin = socket.Pin();
        using OwnedFd ended = EventFd.Create().ThrowIfError("eventfd2");
        ServiceLoop loop = ServiceLoop.Start(service.Id);
        var platform = new MachinePlatform();
        var host = new ServiceHost(service, loop, platform.CreateTransport(loop, socket, UnixSocket.MaxRightsFds), platform);
        Task told = host.Ended.ContinueWith(_ =>
        {
            using FdLease lease = ended.Borrow();
            EventFd.Write(lease.Fd);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        host.Start();

        WaitForEnd(pin.Fd, ended);
        bool isFailed = !told.Wait(s_endTimeout) || host.Ended.Result is not null;
        SystemLog.Stop(TimeSpan.FromSeconds(1));
        return isFailed ? 1 : 0;
    }

    /// <summary>Waits until the service has ended or System is gone. This thread sees that also while a method of the service blocks the loop.</summary>
    private static void WaitForEnd(BorrowedFd control, OwnedFd ended)
    {
        using FdLease lease = ended.Borrow();
        Span<PollFd> descriptors = [new PollFd(control, PollEvents.None), new PollFd(lease.Fd, PollEvents.In)];
        while (true)
        {
            LinuxResult<int> result = Poll.Wait(descriptors);
            if (result.IsError && result.Error == LinuxError.Interrupted) continue;
            result.ThrowIfError("ppoll");
            return;
        }
    }

    /// <summary>Gets the descriptor of System, or <see langword="null"/> if somebody else has started the program.</summary>
    internal static OwnedFd? TakeControlSocket()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return null;
        BorrowedFd descriptor = BorrowedFd.FromRaw(ControlFd);
        LinuxResult<SocketType> type = UnixSocket.GetSocketType(descriptor);
        if (type.IsError || type.Value != SocketType.SeqPacket) return null;

        // A program that the service starts must not get it.
        LinuxIO.CloseRange(ControlFd, ControlFd, CloseRangeFlags.CloExec).ThrowIfError("close_range");
        return new OwnedFd(ControlFd);
    }
}
