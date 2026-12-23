// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A process of a service, with the socket of System as descriptor 3 and the one of the log as descriptor 4.</summary>
internal sealed class ServiceProcess : TestSystem
{
    private const int SigKill = 9;
    private const int LogFd = 4;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly OwnedFd _log; // Nobody reads the messages. They are also in the output of the test.
    private readonly SpawnResult _process;
    private readonly Task<int> _ended;

    /// <param name="assembly">The path of the program.</param>
    /// <param name="environment">More variables for it, such as <c>NAME=value</c>.</param>
    internal ServiceProcess(string assembly, params string[] environment)
    {
        using OwnedFd other = TakeOther();
        using FdLease lease = other.Borrow();
        using OwnedFd nothing = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec)).ThrowIfError("open /dev/null");
        using FdLease input = nothing.Borrow();
        (_log, OwnedFd log) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        using OwnedFd ownedLog = log;
        using FdLease logLease = log.Borrow();

        // With the same settings as ComponentSupervisor.
        _process = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = DotNetPath,
            Arguments = [DotNetPath, assembly],
            Environment = ["DOTNET_EnableDiagnostics=0", "DOTNET_EnableWriteXorExecute=1", "PATH=/usr/bin:/bin", $"XENOATOM_MELODY_LINUX_SHIM_PATH={Environment.GetEnvironmentVariable("XENOATOM_MELODY_LINUX_SHIM_PATH")}", $"{LogServiceWriter.SocketEnvironmentVariable}={LogFd}", .. environment],
            FdMappings = [new(input.Fd, 0), new(BorrowedFd.FromRaw(1), 1), new(BorrowedFd.FromRaw(2), 2), new(lease.Fd, MelodyHost.ControlFd), new(logLease.Fd, LogFd)],
        });
        Assert.IsTrue(_process.IsSuccess, $"{_process.FailedStage}: {_process.Error}");
        _ended = Task.Factory.StartNew(() =>
        {
            using FdLease process = _process.PidFd!.Borrow();
            SigInfo info = PidFd.WaitId(process.Fd).ThrowIfError("waitid");
            return info.ChildCode == ChildWaitCode.Exited ? info.Status : 128 + info.Status;
        }, TaskCreationOptions.LongRunning);
    }

    /// <summary>Gets the program that runs the assembly of a service.</summary>
    internal static string DotNetPath { get; } =
        Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    internal int Id => _process.Pid;

    internal Task StartAsync(string id, string[] contracts, bool isDevelopment = false, string? stateDirectory = null, params NamedDescriptor[] descriptors) =>
        Process.StartAsync(new StartInfo(id, "1.0.0", isDevelopment, stateDirectory, contracts, descriptors), default).WaitAsync(s_timeout);

    internal Task<int> WaitForExitAsync() => _ended.WaitAsync(s_timeout);

    /// <summary>Ends the process at once, wherever it is.</summary>
    internal void Kill()
    {
        using FdLease process = _process.PidFd!.Borrow();
        if (!_ended.IsCompleted) PidFd.SendSignal(process.Fd, SigKill);
    }

    public override async ValueTask DisposeAsync()
    {
        Kill();
        await _ended;
        await base.DisposeAsync();
        _process.Dispose();
        _log.Dispose();
    }
}
