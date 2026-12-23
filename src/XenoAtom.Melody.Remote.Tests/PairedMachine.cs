// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using XenoAtom.Logging;
using XenoAtom.Melody.DevlinkService;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Services.Testing;

[assembly: Parallelize(Scope = ExecutionScope.ClassLevel)]

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>
/// The service <c>melody.devlink</c> on a free port of this computer, paired with a PC of the test. Everything is as on a machine, except System and the way of the pairing file: the keys, TLS, the
/// server and the client.
/// </summary>
internal sealed class PairedMachine : IAsyncDisposable
{
    private static readonly ListWriter s_log = new();

    private readonly PairingFile _pairing;
    private IPEndPoint _endPoint = new(IPAddress.Loopback, 0);

    // The server logs on threads that a TestMachine does not know, so this class collects the messages of all threads.
    static PairedMachine()
    {
        var config = new LogManagerConfig();
        config.RootLogger.MinimumLevel = LogLevel.Debug;
        config.RootLogger.Writers.Add(s_log);
        LogManager.Initialize(config);
    }

    private PairedMachine()
    {
        lock (s_log.Lines) s_log.Lines.Clear();
        Folder = Directory.CreateTempSubdirectory("melody-remote-").FullName;
        Key = PcKey.LoadOrCreate(Folder);
        _pairing = PairingFile.Create("test-vm", Key.Hash);
        Directory.CreateDirectory(FrameworkFolder);
        File.WriteAllText(Path.Combine(FrameworkFolder, "Library.dll"), "a library");
    }

    /// <summary>Gets the folder of the test, which is the one of the user too.</summary>
    internal string Folder { get; }

    internal string FrameworkFolder => Path.Combine(Folder, "XenoAtom.Melody.App", "1.2.3");

    internal PcKey Key { get; }


    internal DevlinkServer Server { get; private set; } = null!;

    internal TestMachine Machine { get; private set; } = null!;

    internal KnownDevice Known => new() { Name = _pairing.Name, Address = "127.0.0.1", Port = _endPoint.Port, MachineKey = _pairing.GetMachineKeyHash() };

    /// <summary>Gets the machine as the paired PC sees it.</summary>
    internal MelodyDevice Device { get; private set; } = null!;

    internal static async Task<PairedMachine> StartAsync(TimeProvider? time = null, params object[] provide)
    {
        var machine = new PairedMachine();
        try
        {
            DevlinkSettings.Read = _ => new DevlinkSettings(machine._pairing, machine._endPoint, machine.FrameworkFolder)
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
    internal async Task<SslStream> ConnectAsync(X509Certificate2? certificate, SslProtocols protocols = SslProtocols.Tls13)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _endPoint.Port);
        var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "somebody",
            EnabledSslProtocols = protocols,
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
