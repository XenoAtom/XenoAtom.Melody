// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.CrashService.Tests;

/// <summary>A process in the cgroup of a component. It runs <c>Program.cs</c>, which crashes in the way that its argument tells.</summary>
internal sealed class CrashingProcess : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly string _group;
    private readonly SpawnResult _process;
    private readonly Task<int> _ended;
    private readonly long _start = Stopwatch.GetTimestamp();

    /// <param name="group">The group in <c>/sys/fs/cgroup</c>, such as <c>melody/system/sample.demo</c>.</param>
    /// <param name="reports">Where .NET writes its report, or <see langword="null"/>.</param>
    /// <param name="arguments">The arguments of the program.</param>
    internal CrashingProcess(string group, string? reports, params string[] arguments)
    {
        _group = "/sys/fs/cgroup/" + group;
        Directory.CreateDirectory(_group);
        using OwnedFd folder = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(_group), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError("open the group");
        using FdLease lease = folder.Borrow();
        using OwnedFd nothing = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open /dev/null");
        using FdLease input = nothing.Borrow();
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        List<string> environment = ["DOTNET_EnableDiagnostics=0", "DOTNET_EnableWriteXorExecute=1", "PATH=/usr/bin:/bin"];
        foreach (string name in new[] { "XENOATOM_MELODY_LINUX_SHIM_PATH", "MELODY_TEST_CGROUP_ROOT" }) environment.Add($"{name}={Environment.GetEnvironmentVariable(name)}");
        if (reports is not null) environment.AddRange(GetReportVariables(reports));
        _process = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = dotnet,
            Arguments = [dotnet, Path.Combine(AppContext.BaseDirectory, "XenoAtom.Melody.CrashService.Tests.dll"), .. arguments],
            Environment = environment,
            // Only a core dump in a file has a limit.
            RLimits = [new(RLimitResource.Core, 512 * 1024 * 1024, 512 * 1024 * 1024)],
            CloneFlags = CloneFlags.IntoCgroup,
            CgroupFd = lease.Fd,
            FdMappings = [new(input.Fd, 0), new(BorrowedFd.FromRaw(1), 1), new(BorrowedFd.FromRaw(2), 2)],
        });
        Assert.IsTrue(_process.IsSuccess, $"{_process.FailedStage}: {_process.Error}");
        _ended = Task.Factory.StartNew(() =>
        {
            using FdLease process = _process.PidFd!.Borrow();
            SigInfo info = PidFd.WaitId(process.Fd).ThrowIfError("waitid");
            return info.ChildCode == ChildWaitCode.Exited ? info.Status : 128 + info.Status;
        }, TaskCreationOptions.LongRunning);
    }

    internal int Id => _process.Pid;

    internal bool HasEnded => _ended.IsCompleted;

    /// <summary>What System sets, so that .NET writes a report into the folder.</summary>
    internal static string[] GetReportVariables(string folder) => ["DOTNET_EnableCrashReportOnly=1", $"DOTNET_CrashReportRootPath={folder}", "DOTNET_CrashReportTimeoutSeconds=5"];

    /// <summary>Waits for the end.</summary>
    /// <returns>The exit code, or 128 and the signal, and how long the process has lived.</returns>
    internal async Task<(int Code, TimeSpan Time)> WaitForExitAsync()
    {
        int code = await _ended.WaitAsync(s_timeout);
        return (code, Stopwatch.GetElapsedTime(_start));
    }

    public void Dispose()
    {
        using (FdLease process = _process.PidFd!.Borrow())
        {
            if (!_ended.IsCompleted) PidFd.SendSignal(process.Fd, 9);
        }

        _ended.Wait(s_timeout);
        _process.Dispose();
        new CgroupManager(_group).KillAndRemoveAllCgroups();
        for (string group = _group; group != "/sys/fs/cgroup"; group = Path.GetDirectoryName(group)!)
        {
            try
            {
                Directory.Delete(group);
            }
            catch (IOException)
            {
                return; // Others still use it.
            }
        }
    }
}
