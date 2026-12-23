// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DevlinkService;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The PC works with a machine.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class MelodyDeviceTests
{
    [TestMethod]
    public async Task AContract_IsCalled_AlsoAfterARestart()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        IEcho echo = machine.Device.Open<IEcho>();
        Assert.AreEqual("höllo", await echo.EchoAsync("höllo"));
        Assert.AreEqual("two", await echo.EchoAsync("two"));

        int sum = 0;
        await foreach (int value in echo.CountAsync(1000)) sum += value;
        Assert.AreEqual(499_500, sum);

        await machine.RestartAsync();
        Assert.AreEqual("three", await echo.EchoAsync("three"));
    }

    [TestMethod]
    public async Task ACall_WaitsForAMachineThatStillBoots()
    {
        int port;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        await using var device = new MelodyDevice(machine.Known with { Port = port }, machine.Key);
        Task<string> call = device.Open<IEcho>().EchoAsync("hello");
        await Task.Delay(300);
        Assert.IsFalse(call.IsCompleted);

        // The forwarded port of a VM exists before the machine.
        using var forwarder = new TcpListener(IPAddress.Loopback, port);
        forwarder.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client = await forwarder.AcceptTcpClientAsync();
                var server = new TcpClient();
                await server.ConnectAsync(IPAddress.Loopback, machine.Known.Port);
                _ = client.GetStream().CopyToAsync(server.GetStream());
                _ = server.GetStream().CopyToAsync(client.GetStream());
            }
        });
        Assert.AreEqual("hello", await call);
    }

    [TestMethod]
    public async Task AMachineThatDoesNotAnswer_IsAnErrorThatTellsWhatToDo()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await machine.Machine.StopAsync();
        foreach (double seconds in (double[])[0.1, 1.5])
        {
            await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(seconds) });
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IDevlink>().GetDeviceAsync());
            MelodyDeviceException explained = device.Explain(exception);
            Assert.StartsWith($"test-vm does not answer at 127.0.0.1:{machine.Known.Port}: ", explained.Message);
            Assert.AreEqual("Check that it runs and that its cable is connected. 'melody devices' shows the machines that this PC finds in its network.", explained.NextStep);
        }
    }

    [TestMethod]
    public async Task OnlyThePairedPC_GetsIn()
    {
        // TLS 1.2 tells a client about its certificate at another time, and so in another way.
        if (PairedMachine.Protocol != SslProtocols.Tls13) Assert.Inconclusive("Needs a server for TLS 1.3, which .NET does not have on macOS. DevlinkTests checks the same with a VM.");
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using PcKey stranger = PcKey.LoadOrCreate(Path.Combine(machine.Folder, "stranger"));
        await using (var device = new MelodyDevice(machine.Known, stranger))
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IEcho>().EchoAsync("let me in"));
            Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
            Assert.StartsWith("test-vm does not let this PC in.", exception.Message);
        }

        // Its own client can go on after TLS, and gets nothing.
        await AssertClosedAsync(machine.ConnectAsync(stranger.Certificate));
        await AssertClosedAsync(machine.ConnectAsync(null));
        await AssertClosedAsync(machine.ConnectAsync(machine.Key.Certificate, SslProtocols.Tls12));
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, machine.Known.Port);
            await AssertClosedAsync(client.GetStream());
        }

        // A name does not help, and dates do not harm.
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 sameName = PairingFile.CreateCertificate(Environment.MachineName, key);
        await AssertClosedAsync(machine.ConnectAsync(sameName));
        foreach (int years in (int[])[-9, 9])
        {
            using X509Certificate2 otherDates = CreateWithDates(machine, DateTimeOffset.UtcNow.AddYears(years));
            await using SslStream stream = await machine.ConnectAsync(otherDates);
            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: melody\r\n\r\n"u8.ToArray());
            byte[] answer = new byte[100];
            Assert.IsGreaterThan(12, await stream.ReadAsync(answer));
            Assert.AreEqual("HTTP/1.1 404", Encoding.ASCII.GetString(answer, 0, 12));
        }

        // Many attempts, one message.
        Assert.HasCount(1, PairedMachine.GetLog("[WARN]"), string.Join('\n', PairedMachine.GetLog(string.Empty)));
        Assert.HasCount(1, PairedMachine.GetLog("Refused a connection: 127.0.0.1 has another key than the PCs that are paired."));
        Assert.AreEqual("still here", await machine.Device.Open<IEcho>().EchoAsync("still here"));
    }

    /// <summary>The target of the image requires this service, so its failure would end System.</summary>
    [TestMethod]
    public async Task AMachineWithoutAPairing_ListensNowhere_AndItsServiceDoesNotFail()
    {
        await using PairedMachine machine = await PairedMachine.StartWithoutPairingAsync();

        Assert.IsNull(machine.Server);
        Assert.HasCount(1, PairedMachine.GetLog("This machine is not paired with a PC, so nobody can reach it."));
        Assert.AreEqual(Environment.MachineName, (await machine.Machine.Open<IDevlink>().GetDeviceAsync(CancellationToken.None)).Name);
    }

    [TestMethod]
    public async Task AnotherComputer_GetsNothingFromThePC()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        await using var device = new MelodyDevice(machine.Known with { MachineKey = machine.Key.Hash }, machine.Key);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IEcho>().EchoAsync("hello"));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
        Assert.AreEqual($"The computer at 127.0.0.1:{machine.Known.Port} is not test-vm: it has another key. Nothing was sent to it.", exception.Message);
        MelodyDeviceException refusal = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendAsync(new RemoteFile("a"u8.ToArray()), CancellationToken.None));
        Assert.AreEqual(exception.Message, refusal.Message);
    }

    [TestMethod]
    public async Task ManyConnectionsWithoutAKey_DoNotKeepThePCOut()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        var strangers = new List<TcpClient>();
        try
        {
            for (int i = 0; i < 200; i++)
            {
                var client = new TcpClient();
                strangers.Add(client);
                await client.ConnectAsync(IPAddress.Loopback, machine.Known.Port);
            }
            Assert.AreEqual("in", await machine.Device.Open<IEcho>().EchoAsync("in"));
            Assert.IsLessThanOrEqualTo(ConnectionGate.MaxUnprovenOfAddress, machine.Server.Gate.Counts.Unproven);
        }
        finally
        {
            foreach (TcpClient client in strangers) client.Dispose();
        }

        await machine.Device.DisposeAsync();
        await WaitAsync(() => machine.Server.Gate.Counts == (0, 0));
    }

    [TestMethod]
    public async Task TooManyConnectionsWithTheKey_AreAnErrorThatTellsIt()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        var streams = new List<SslStream>();
        try
        {
            for (int i = 0; i < ConnectionGate.MaxProven; i++) streams.Add(await machine.ConnectAsync(machine.Key.Certificate));
            await WaitAsync(() => machine.Server.Gate.Counts == (0, ConnectionGate.MaxProven));
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.Open<IEcho>().EchoAsync("one more"));
            Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
            Assert.StartsWith("test-vm has too many open connections.", exception.Message);
            await WaitAsync(() => machine.Server.Gate.Counts == (0, ConnectionGate.MaxProven));
        }
        finally
        {
            foreach (SslStream stream in streams) await stream.DisposeAsync();
        }
        await WaitAsync(() => machine.Server.Gate.Counts == (0, 0));
        Assert.AreEqual("again", await machine.Device.Open<IEcho>().EchoAsync("again"));
    }

    [TestMethod]
    public async Task TheReason_WhyAServiceEndsTheConnection_ReachesThePC()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        IEcho echo = machine.Device.Open<IEcho>();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => echo.EndAsync());
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
        Assert.AreEqual("This client asks too much.", exception.Message);
        Assert.AreEqual("again", await echo.EchoAsync("again"));

        // As System refuses a contract.
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.Open<IServices>().ListAsync());
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, exception.Code);
        Assert.AreEqual("The test provides no melody.services 1.", exception.Message);
    }

    [TestMethod]
    public async Task APCThatHasStopped_KeepsNoConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        await using SslStream stream = await machine.ConnectAsync(machine.Key.Certificate);
        await stream.WriteAsync("GET /rpc/unknown HTTP/1.1\r\nHost: melody\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n"u8.ToArray());

        // The contract ends at once, with a reason. This PC never answers the end.
        await WaitAsync(() => machine.Server.Gate.Counts == (0, 1));
        await WaitAsync(() => machine.Server.Gate.Counts == (0, 0));
    }

    [TestMethod]
    public async Task AConnectionThatQemuCloses_IsOpenedAgain()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Inconclusive("QEMU does this only on macOS.");
        await using PairedMachine machine = await PairedMachine.StartAsync();
        using var qemu = new TcpListener(IPAddress.Loopback, 0);
        qemu.Start();
        int count = 0;
        Task forwarding = Task.Run(async () =>
        {
            while (++count <= 2)
            {
                using Socket closed = await qemu.AcceptSocketAsync();
                await closed.ReceiveAsync(new byte[1].AsMemory()); // The rest stays unread, so the end is a reset.
                closed.LingerState = new LingerOption(true, 0);
            }
            using TcpClient pc = await qemu.AcceptTcpClientAsync(), forwarded = new();
            await forwarded.ConnectAsync(IPAddress.Loopback, machine.Known.Port);
            await Task.WhenAny(pc.GetStream().CopyToAsync(forwarded.GetStream()), forwarded.GetStream().CopyToAsync(pc.GetStream()));
        });

        using (var link = new DeviceLink(machine.Known with { Port = ((IPEndPoint)qemu.LocalEndpoint).Port }, machine.Key, static () => null))
        {
            await link.SendFileAsync(new RemoteFile("content"u8.ToArray()), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        }
        await forwarding.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.AreEqual(3, count);
    }

    [TestMethod]
    public async Task APCThatHasGone_KeepsNoConnection_AlsoWhenTheServiceDoesNotRead()
    {
        string folder = Directory.CreateTempSubdirectory("melody-server-").FullName;
        using PcKey key = PcKey.LoadOrCreate(folder);
        PairingFile pairing = PairingFile.Create("test-vm", key.Hash);
        var service = new DeafService();
        var server = new DevlinkServer(new DevlinkSettings(pairing, new IPEndPoint(IPAddress.Loopback, 0), folder) { Protocol = PairedMachine.Protocol }, new FileStore(folder, TimeProvider.System), new PairedPcs(folder, pairing, LogManager.GetLogger("test")), new SessionList(TimeProvider.System),
            (_, _, _) => Task.FromResult<IJsonRpcTransport>(service), new TunnelServer(static (_, _) => throw new NotSupportedException()), LogManager.GetLogger("test"));
        await server.StartAsync(CancellationToken.None);
        try
        {
            var known = new KnownDevice { Name = pairing.Name, Address = "127.0.0.1", Port = server.EndPoint.Port, MachineKey = pairing.GetMachineKeyHash() };
            using var link = new DeviceLink(known, key, static () => null);
            IJsonRpcTransport pc = await link.OpenAsync("test.deaf", 1, CancellationToken.None);
            for (int i = 0; i < 10; i++) await pc.SendAsync(new JsonRpcMessage("[]"u8.ToArray()), CancellationToken.None);
            await service.HasMessage.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual((0, 1), server.Gate.Counts);
            await pc.DisposeAsync();
            await WaitAsync(() => server.Gate.Counts == (0, 0));
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task ADescriptor_DoesNotLeaveTheMachine_AndOnlyItsCallFails()
    {
        var service = new Echo();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: service);
        IEcho echo = machine.Device.Open<IEcho>();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => echo.OpenAsync());
        Assert.AreEqual("next", await echo.EchoAsync("next"));
        Assert.AreEqual(0, service.OpenFiles);

        using var file = OwnedFd.CreateForTesting(1234, static _ => 0);
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => echo.UseAsync(file));
        Assert.AreEqual("next", await echo.EchoAsync("next"));
    }

    [TestMethod]
    public async Task TheMachine_TellsWhichFrameworkItHas_AndWhoUsesIt()
    {
        var time = new FakeTimeProvider();
        await using PairedMachine machine = await PairedMachine.StartAsync(time);
        IDevlink devlink = machine.Device.Open<IDevlink>();
        DeviceInfo info = await devlink.GetDeviceAsync();
        Assert.AreEqual("test-vm", info.Name);
        Assert.AreEqual("1.2.3", info.FrameworkVersion);
        Assert.AreEqual(RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(), info.Architecture);
        Assert.AreSequenceEqual([new DeviceAssembly("Library.dll", Convert.ToHexStringLower(SHA256.HashData("a library"u8)))], info.Assemblies);

        Assert.AreEqual(new DeviceClaim(true, "an agent", TimeSpan.FromMinutes(10)), await devlink.ClaimAsync("an agent", 10));
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.AreEqual(new DeviceClaim(false, "an agent", TimeSpan.FromMinutes(6)), await devlink.ClaimAsync("somebody", 10));
        Assert.AreEqual(new DeviceClaim(true, "an agent", TimeSpan.FromMinutes(5)), await devlink.ClaimAsync("an agent", 5));
        await devlink.ReleaseAsync("somebody");
        Assert.IsFalse((await devlink.ClaimAsync("somebody", 10)).IsGranted);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.IsTrue((await devlink.ClaimAsync("somebody", 10)).IsGranted);
        await devlink.ReleaseAsync("somebody");
        Assert.IsTrue((await devlink.ClaimAsync("an agent", 10)).IsGranted);
        foreach ((string owner, int minutes) in new[] { ("", 10), ("an agent", 0), ("an agent", 61) })
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => devlink.ClaimAsync(owner, minutes));
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, exception.Code);
        }
    }

    /// <summary>The process of the test has no framework of Melody, so it looks for the one of .NET.</summary>
    [TestMethod]
    public void AFramework_IsFound()
    {
        Assert.AreEqual(Path.GetDirectoryName(typeof(object).Assembly.Location), DevlinkSettings.FindFramework("Microsoft.NETCore.App"));
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() => DevlinkSettings.FindFramework("NETCore.App"));
        Assert.Contains("NETCore.App", error.Message);
    }

    [TestMethod]
    public async Task Files_AreSentOnce_AndOnlyWithTheRightContent()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        RemoteFile[] files = [.. Enumerable.Range(0, 30).Select(static i => new RemoteFile(RandomNumberGenerator.GetBytes(i * 1000)))];
        Assert.AreEqual(30, await machine.Device.SendAsync(files, CancellationToken.None));
        Assert.AreEqual(0, await machine.Device.SendAsync(files, CancellationToken.None));

        await machine.RestartAsync();
        var another = new RemoteFile("another"u8.ToArray());
        Assert.AreEqual(1, await machine.Device.SendAsync([.. files, another], CancellationToken.None));

        byte[] large = RandomNumberGenerator.GetBytes(3_000_000);
        string path = Path.Combine(machine.Folder, "large");
        await File.WriteAllBytesAsync(path, large);
        var fromDisk = new RemoteFile(path, large.Length, Convert.ToHexStringLower(SHA256.HashData(large)));
        Assert.AreEqual(1, await machine.Device.SendAsync([fromDisk], CancellationToken.None));
        Assert.AreEqual(0, await machine.Device.SendAsync([fromDisk], CancellationToken.None));

        MelodyDeviceException exception = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.SendAsync(new RemoteFile("changed"u8.ToArray()) { Sha256 = files[0].Sha256 }, CancellationToken.None));
        Assert.Contains($"The content has the SHA-256 {Convert.ToHexStringLower(SHA256.HashData("changed"u8))}, and not {files[0].Sha256}.", exception.Message);
        JsonRpcException wrongHash = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.Open<IDevlink>().GetMissingFilesAsync(["../x"]));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, wrongHash.Code);
    }

    [TestMethod]
    public async Task ABadRequest_GetsAnAnswerThatHelps()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        string hash = Convert.ToHexStringLower(SHA256.HashData([]));
        foreach ((string request, string status, string text) in new[]
        {
            ("GET /", "404", "There are /rpc/<contract>?version=1 and /tunnel for a WebSocket"),
            ("GET /rpc/test.echo?version=1", "400", "A contract is opened with a WebSocket."),
            ("GET /tunnel", "400", "A tunnel is opened with a WebSocket."),
            ("GET /rpc/test.echo?version=0", "400", "a number from 1 on"),
            ("GET /rpc/test.echo?version=+1", "400", "a number from 1 on"),
            ("GET /rpc/test.echo?version=%201", "400", "a number from 1 on"),
            ("GET /rpc/test.echo?version=1&version=2", "400", "a number from 1 on"),
            ($"GET /files/{hash}", "405", "with PUT"),
            ("PUT /files/..%2f..%2fetc%2fpasswd", "400", "64 hexadecimal digits"),
            ($"PUT /files/{hash.ToUpperInvariant()}", "400", "64 hexadecimal digits"),
            ($"PUT /files/{hash}", "411", "Content-Length"),
            ("POST /screen.png", "405", "with GET"),
            ("GET /screen.png?surface=-1", "400", "a number of a surface"),
            ("GET /screen.png?quiet=10001", "400", "10000 at most"),
            ("GET /screen.png?quiet=1&quiet=2", "400", "10000 at most"),
            ("GET /screen.png", "404", "melody.display"),
        })
        {
            await using SslStream stream = await machine.ConnectAsync(machine.Key.Certificate);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{request} HTTP/1.1\r\nHost: melody\r\nConnection: close\r\n{(status == "411" ? "Transfer-Encoding: chunked\r\n\r\n0\r\n" : string.Empty)}\r\n"));
            string answer = await new StreamReader(stream).ReadToEndAsync();
            Assert.StartsWith($"HTTP/1.1 {status} ", answer);
            Assert.Contains(text, answer);
        }
    }

    /// <summary>Never takes a message, and says nothing.</summary>
    private sealed class DeafService : IJsonRpcTransport
    {
        private readonly TaskCompletionSource<JsonRpcMessage?> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource HasMessage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MaxAttachments => 0;

        public async ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken)
        {
            HasMessage.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken) => new(_end.Task);

        public ValueTask DisposeAsync()
        {
            _end.TrySetResult(null);
            return ValueTask.CompletedTask;
        }
    }

    private static X509Certificate2 CreateWithDates(PairedMachine machine, DateTimeOffset start)
    {
        using X509Certificate2 key = X509CertificateLoader.LoadPkcs12FromFile(Path.Combine(machine.Folder, PcKey.FileName), null, X509KeyStorageFlags.Exportable);
        using ECDsa ecdsa = key.GetECDsaPrivateKey()!;
        using X509Certificate2 certificate = new CertificateRequest("CN=pc", ecdsa, HashAlgorithmName.SHA256).CreateSelfSigned(start, start.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }

    private static async Task AssertClosedAsync(Task<SslStream> connecting)
    {
        try
        {
            await using SslStream stream = await connecting;
            await AssertClosedAsync(stream);
        }
        catch (Exception exception) when (exception is AuthenticationException or IOException)
        {
            // Before the end of the handshake.
        }
    }

    private static async Task AssertClosedAsync(Stream stream)
    {
        try
        {
            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: melody\r\n\r\n"u8.ToArray());
            using var answer = new MemoryStream();
            await stream.CopyToAsync(answer).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.DoesNotContain("HTTP", Encoding.ASCII.GetString(answer.ToArray()));
        }
        catch (IOException)
        {
            // Closed without a word.
        }
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (int i = 0; !condition(); i++)
        {
            Assert.IsLessThan(200, i, "It did not happen in 10 seconds.");
            await Task.Delay(50);
        }
    }
}
