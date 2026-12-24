// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using XenoAtom.Logging;
using XenoAtom.Melody.DevlinkService;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Storage;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>
/// The service <c>melody.devlink</c> on a free port of this computer, paired with a PC of the test. Everything is as on a machine, except System and the way of the pairing file: the keys, TLS, the
/// server and the client.
/// </summary>
internal sealed class PairedMachine : IAsyncDisposable
{
    /// <summary>A name that no other test process on this computer uses, for what everybody here sees, such as a named pipe.</summary>
    internal static readonly string UniqueName = $"test-vm-{Environment.ProcessId}";

    private static readonly ListWriter s_log = new();
    private static readonly ConcurrentDictionary<int, Socket> s_sockets = [];
    private static int s_lastDescriptor = 1_000;

    /// <summary>
    /// The version of TLS on both sides. .NET has no server for TLS 1.3 on macOS, so the tests there use the older one. The tests with a VM have the real server, and TLS 1.3 on each computer.
    /// </summary>
    internal static readonly SslProtocols Protocol = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls13;

    private readonly PairingFile _pairing;
    private IPEndPoint _endPoint = new(IPAddress.Loopback, 0);

    // The server logs on threads that a TestMachine does not know, so this class collects the messages of all threads.
    static PairedMachine()
    {
        DeviceLink.Protocol = Protocol;
        var config = new LogManagerConfig();
        config.RootLogger.MinimumLevel = LogLevel.Debug;
        config.RootLogger.Writers.Add(s_log);
        LogManager.Initialize(config);
        TestNetwork.Leave(); // The real one of this PC could have a machine.
    }

    private PairedMachine(string name)
    {
        lock (s_log.Lines) s_log.Lines.Clear();
        Folder = Directory.CreateTempSubdirectory("melody-remote-").FullName;
        Key = PcKey.LoadOrCreate(Folder);
        _pairing = PairingFile.Create(name, Key.Hash);
        Directory.CreateDirectory(FrameworkFolder);
        File.WriteAllText(Path.Combine(FrameworkFolder, "Library.dll"), "a library");
    }

    /// <summary>Gets the folder of the test, which is the one of the user too.</summary>
    internal string Folder { get; }

    internal string FrameworkFolder => Path.Combine(Folder, "XenoAtom.Melody.App", "1.2.3");

    internal PcKey Key { get; }

    /// <summary>Gets or sets the architecture that the machine tells after its next start.</summary>
    internal string Architecture { get; set; } = SystemImageInfo.CurrentArchitecture;

    /// <summary>Gets the server, or <see langword="null"/> when the machine is not paired.</summary>
    internal DevlinkServer Server { get; private set; } = null!;

    internal TestMachine Machine { get; private set; } = null!;

    internal KnownDevice Known => new() { Name = _pairing.Name, Address = "127.0.0.1", Port = _endPoint.Port, MachineKey = _pairing.GetMachineKeyHash() };

    /// <summary>Gets the contracts of the test.</summary>
    internal object[] Provided { get; private init; } = [];

    /// <summary>Gets the machine as the paired PC sees it.</summary>
    internal MelodyDevice Device { get; private set; } = null!;

    /// <summary>Leaves a test out that checks how <see cref="MelodyDevice"/> notices that the machine refuses its key. TLS 1.2 tells it at another time, and so in another way.</summary>
    internal static void RequireTls13()
    {
        if (Protocol != SslProtocols.Tls13) Assert.Inconclusive("Needs a server for TLS 1.3, which .NET does not have on macOS. DevlinkTests checks the same with a VM.");
    }

    internal static Task<PairedMachine> StartAsync(TimeProvider? time = null, params object[] provide) => StartAsync("test-vm", isPaired: true, time, provide);

    /// <summary>Starts the service on a machine with another name than <c>test-vm</c>.</summary>
    internal static Task<PairedMachine> StartAsync(string name, params object[] provide) => StartAsync(name, isPaired: true, null, provide);

    /// <summary>Starts the service on a machine without a pairing file. <see cref="Device"/> does not reach it.</summary>
    internal static Task<PairedMachine> StartWithoutPairingAsync() => StartAsync("test-vm", isPaired: false, null, []);

    private static async Task<PairedMachine> StartAsync(string name, bool isPaired, TimeProvider? time, object[] provide)
    {
        var machine = new PairedMachine(name) { Provided = provide };
        try
        {
            DevlinkSettings.Read = _ => CreateSettings(machine, isPaired) with
            {
                OnListening = server =>
                {
                    machine.Server = server;
                    machine._endPoint = server.EndPoint; // The same one after a restart.
                },
            };
            machine.Machine = await TestMachine.StartAsync<DevlinkService.DevlinkService>(new TestMachineOptions
            {
                Provide = provide,
                Time = time,
            });
            machine.Device = new MelodyDevice(machine.Known, machine.Key);
            return machine;
        }
        catch
        {
            await machine.DisposeAsync();
            throw;
        }
    }

    private static DevlinkSettings CreateSettings(PairedMachine machine, bool isPaired)
    {
        var settings = new DevlinkSettings(isPaired ? machine._pairing : null, machine._endPoint, machine.FrameworkFolder) { Protocol = Protocol, Architecture = machine.Architecture };
        if (isPaired) settings = settings with { MachineName = machine._pairing.Name };
        return LinuxRuntimeInfo.IsSupportedLinuxTarget ? settings : settings with { OpenSocket = static descriptor => s_sockets.TryRemove(descriptor.DangerousGetRawFd(), out Socket? socket) ? socket : throw new InvalidOperationException("The test has no such socket.") };
    }

    /// <summary>Connects two sockets.</summary>
    internal static async Task<(Socket One, Socket Two)> CreateSocketPairAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var one = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await one.ConnectAsync(listener.LocalEndpoint);
        return (one, await listener.AcceptSocketAsync());
    }

    /// <summary>Makes a descriptor of a socket, as System gives it to a service. On Windows, it is a number that only the service of this test knows.</summary>
    /// <param name="socket">The socket. It belongs to the descriptor then.</param>
    internal static OwnedFd CreateDescriptor(Socket socket)
    {
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            var descriptor = new OwnedFd((int)socket.Handle);
            socket.SafeHandle.SetHandleAsInvalid();
            return descriptor;
        }
        int number = Interlocked.Increment(ref s_lastDescriptor);
        s_sockets[number] = socket;
        return OwnedFd.CreateForTesting(number, static _ => 0);
    }

    /// <summary>Ends the process of the service and starts another one.</summary>
    internal async Task RestartAsync()
    {
        // The end of a real process closes its port.
        await Server.StopAsync(new CancellationToken(canceled: true));
        await Machine.RestartAsync();
    }

    /// <summary>Gets the messages of the service that contain a text.</summary>
    internal static string[] GetLog(string text)
    {
        lock (s_log.Lines) return [.. s_log.Lines.Where(line => line.Contains(text, StringComparison.Ordinal))];
    }

    /// <summary>Connects as somebody who has written his own client.</summary>
    internal async Task<SslStream> ConnectAsync(X509Certificate2? certificate, SslProtocols? protocol = null)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _endPoint.Port);
        var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "somebody",
            EnabledSslProtocols = protocol ?? Protocol,
            ClientCertificateContext = certificate is null ? null : SslStreamCertificateContext.Create(certificate, null, offline: true),
            RemoteCertificateValidationCallback = static (_, _, _, _) => true,
        });
        return stream;
    }

    private sealed class ListWriter : LogWriter
    {
        internal List<string> Lines { get; } = [];

        protected override void Log(LogMessage message)
        {
            string line = $"[{message.Level.ToShortString()}] {message.Text} {message.ExceptionText}";
            Console.WriteLine(line);
            lock (Lines) Lines.Add(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Device is not null) await Device.DisposeAsync();
        if (Machine is not null) await Machine.DisposeAsync();
        DevlinkSettings.Read = static _ => throw new InvalidOperationException("The test has no pairing.");
        Key.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}
