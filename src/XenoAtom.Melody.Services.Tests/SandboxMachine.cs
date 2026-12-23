// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Control;
using Command = System.Diagnostics.Process;
using CommandStartInfo = System.Diagnostics.ProcessStartInfo;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>Starts services in the sandbox that System gives to them, with the test in the place of System. It needs root on Melody's kernel, so everywhere else the test is inconclusive.</summary>
internal sealed class SandboxMachine : IDisposable
{
    private readonly ComponentSupervisor _supervisor;
    private readonly string _cgroups;

    internal SandboxMachine()
    {
        string? parent = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT");
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || string.IsNullOrEmpty(parent) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");

        // The sandbox does not pass on where the library is, so each service finds it in its folder.
        string library = Path.Combine(AppContext.BaseDirectory, "libxenoatom_linux.so");
        if (!File.Exists(library)) File.Copy(Environment.GetEnvironmentVariable("XENOATOM_LINUX_SHIM_PATH")!, library);

        string name = $"sandbox-{Guid.NewGuid():N}";
        _cgroups = $"{parent}/{name}";
        StateRoot = $"/{name}";
        _supervisor = new ComponentSupervisor(new CgroupManager(_cgroups)) { LastCgroups = new CgroupManager($"{parent}/last-{name}"), StateRoot = StateRoot };
    }

    /// <summary>Gets the directory with the state directories. They stay when a service starts again.</summary>
    internal string StateRoot { get; }

    /// <summary>Starts the process of a service from the folder of the test. It then waits for <see cref="SandboxedService.StartAsync"/>.</summary>
    /// <param name="manifest">What the service asks for, from its <c>service.json</c>.</param>
    /// <param name="rule">What the image grants to it.</param>
    /// <param name="environment">More variables that System sets.</param>
    internal SandboxedService Spawn(ServiceManifest manifest, ServiceRule rule, Dictionary<string, string>? environment = null)
    {
        // Only the contracts need the other services of the plan, and the sandbox does not know them. Nobody there sets a condition.
        BootPlan plan = BootPlanBuilder.Build(new ImageDeclaration { Grants = [new() { Id = "a.other", Uid = 950 }], Targets = [new("main", ["a.other"]) { IsDefault = true }] },
            [new() { Path = "services/a.other", Manifest = manifest with { Id = "a.other", Entry = "other.dll", Use = new(), WaitFor = [] } }]).Plan!;
        return new SandboxedService(_supervisor, manifest, ServiceRights.Compute(plan, manifest, rule), environment ?? []);
    }

    /// <summary>Runs a command as root, outside of the sandbox.</summary>
    /// <returns>Its output.</returns>
    internal static string Shell(string command)
    {
        using var process = Command.Start(new CommandStartInfo("/bin/sh", ["-c", $"{{ {command}; }} 2>&1"]) { RedirectStandardOutput = true })!;
        string output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, $"{command}: {output}");
        return output;
    }

    public void Dispose()
    {
        foreach (CgroupManager groups in new[] { new CgroupManager(_cgroups), _supervisor.LastCgroups })
        {
            groups.KillAndRemoveAllCgroups();
            if (Directory.Exists(groups.RootPath)) Directory.Delete(groups.RootPath);
        }

        if (Directory.Exists(StateRoot)) Directory.Delete(StateRoot, recursive: true);
    }
}

/// <summary>A process of <see cref="SandboxMachine"/>.</summary>
internal sealed class SandboxedService : TestSystem
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly ServiceManifest _manifest;
    private readonly ServiceRights _rights;
    private readonly string? _stateDirectory;
    private readonly NamedDescriptor[] _opened;
    private readonly OwnedFd _log;
    private readonly Task<ProcessExitStatus> _ended;

    internal SandboxedService(ComponentSupervisor supervisor, ServiceManifest manifest, ServiceRights rights, Dictionary<string, string> environment)
    {
        _manifest = manifest;
        _rights = rights;
        _stateDirectory = rights.State ? $"{supervisor.StateRoot}/{manifest.Id}" : null;
        _opened = [.. KernelRights.OpenDescriptors(rights.Kernel).Select(static item => new NamedDescriptor(item.Name, item.Descriptor))];
        using OwnedFd control = TakeOther();
        (_log, OwnedFd log) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        using (log)
        {
            Supervised = supervisor.StartService(new ServiceLaunchSpec
            {
                Id = manifest.Id, Folder = AppContext.BaseDirectory.TrimEnd('/'), Entry = manifest.Entry, Rights = rights, Control = control, Log = log, Group = $"system/{manifest.Id}", Environment = environment,
                WritesErrorsToKernelLog = true, // Why .NET has ended the process is then on the console of the VM.
            });
        }

        _ended = Task.Factory.StartNew(() =>
        {
            ProcessExitStatus status;
            while (!Supervised.TryPollExit(out status)) Thread.Sleep(10);
            return status;
        }, TaskCreationOptions.LongRunning);
    }

    /// <summary>Gets the process.</summary>
    internal SupervisedProcess Supervised { get; }

    /// <summary>Starts the service and waits until it is ready. What it calls has to be provided before.</summary>
    /// <param name="kept">What an earlier process gave to <see cref="IMelodySystem.KeepAsync"/>.</param>
    internal Task StartAsync(params NamedDescriptor[] kept) =>
        Process.StartAsync(new StartInfo(_manifest.Id, _manifest.Version, IsDevelopment: false, _stateDirectory, Contracts, [.. _opened, .. kept]), default).WaitAsync(s_timeout);

    /// <summary>Opens a contract of the service.</summary>
    internal async Task<T> OpenAsync<T>(string contract, string[] permissions, int maxAttachments = 0) where T : class
    {
        (T client, OwnedFd other) = CreateClient<T>(maxAttachments);
        using (other) await Process.AcceptAsync(contract, 1, new ServiceCaller("melody.system", 0, permissions), other, default).WaitAsync(s_timeout);
        return client;
    }

    internal Task<ProcessExitStatus> WaitForExitAsync() => _ended.WaitAsync(s_timeout);

    /// <summary>Gets the messages that the service has written since the last call, for a test that fails.</summary>
    internal string ReadMessages()
    {
        var text = new StringBuilder();
        var packet = new byte[LogServiceProtocol.MaxPacketSize];
        using FdLease socket = _log.Borrow();
        while (UnixSocket.PeekPacket(socket.Fd, packet).TryGetValue(out int length) && length > LogServiceProtocol.HeaderSize)
        {
            UnixSocket.RemovePacket(socket.Fd).ThrowIfError("recvmsg");
            if (LogRecord.Read(packet.AsSpan(LogServiceProtocol.HeaderSize, length - LogServiceProtocol.HeaderSize), out LogRecord record, out _) != OperationStatus.Done) continue;
            text.AppendLine($"{record.Level} {Encoding.UTF8.GetString(record.Text)}").AppendLine(record.HasExceptionText ? Encoding.UTF8.GetString(record.ExceptionText) : "");
        }
        return text.ToString();
    }

    public override async ValueTask DisposeAsync()
    {
        Supervised.KillGroup();
        await _ended;
        await base.DisposeAsync();
        Supervised.Dispose();
        _log.Dispose();
        foreach (NamedDescriptor item in _opened) item.Descriptor.Dispose();
    }
}
