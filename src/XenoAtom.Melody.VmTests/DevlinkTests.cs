// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The way of the paired PCs into a machine.
/// </summary>
[TestClass]
public sealed class DevlinkTests : VmTest
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("2020-01-01")] // Of a machine without a battery. The key counts, not the dates of its certificate.
    public async Task Only_the_paired_PC_gets_in(string? date)
    {
        await using var vm = await MelodyVm.StartAsync(new() { StartTime = date is null ? null : DateTimeOffset.Parse($"{date}T00:00:00Z", CultureInfo.InvariantCulture) });
        var clock = Stopwatch.StartNew();
        DeviceStatus status = await vm.Device.GetStatusAsync(TestContext.CancellationToken);
        TestContext.WriteLine($"The PC got the first answer {clock.Elapsed.TotalSeconds:0.0} s after the start of QEMU. {status}");
        Assert.IsTrue(status.IsOnline, status.Problem);
        Assert.AreEqual(ServiceState.Ready, (await vm.Device.Open<IServices>().ListAsync()).Single(static service => service.Id == "melody.devlink").State);

        using PcKey stranger = PcKey.LoadOrCreate(Path.Combine(VmTestFolder.Current.Path, "stranger"));
        await using (var device = new MelodyDevice(vm.Device.Device, stranger))
        {
            JsonRpcException refused = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IServices>().ListAsync());
            Assert.AreEqual(JsonRpcErrorCodes.Denied, refused.Code, refused.Message);
        }

        await AssertRefusedAsync(vm, SslProtocols.Tls13, null);
        await AssertRefusedAsync(vm, SslProtocols.Tls13, stranger);
        await AssertRefusedAsync(vm, SslProtocols.Tls12, VmTestFolder.Current.Key);
        await AssertRefusedAsync(vm, null, null);

        // The refusals are in the log, and changed nothing for the PC.
        List<LogEntry> warnings = await ReadAsync(vm.Device.Open<ILog>(), new LogQuery(Level: XenoAtom.Logging.LogLevel.Warn, Component: "melody.devlink"));
        foreach (LogEntry warning in warnings) TestContext.WriteLine($"{warning.Time:HH:mm:ss} {warning.Text}");
        Assert.IsNotEmpty(warnings);
    }

    [TestMethod]
    public async Task A_second_PC()
    {
        await using var vm = await MelodyVm.StartAsync(new());
        using PcKey laptop = PcKey.LoadOrCreate(Path.Combine(VmTestFolder.Current.Path, "laptop"));
        await using var second = new MelodyDevice(vm.Device.Device, laptop);
        Assert.IsTrue((await vm.Device.GetStatusAsync(TestContext.CancellationToken)).IsOnline); // The laptop has only 10 s for a call, and the machine still starts.
        await AssertDeniedAsync();
        await vm.Device.AddPcAsync("laptop", laptop.Hash, TestContext.CancellationToken);
        int? process = await GetProcessAsync();

        // The next process of the service has read what this one wrote in its sandbox.
        try
        {
            await second.Open<IServices>().RestartAsync("melody.devlink", TestContext.CancellationToken);
        }
        catch (JsonRpcException exception) when (exception.MayHaveRun)
        {
            // The answer would come through the service that ends.
        }
        while (await GetProcessAsync() is var next && (next is null || next == process)) await Task.Delay(50, TestContext.CancellationToken);

        await using (IAsyncEnumerator<DevlinkSession[]> sessions = vm.Open<IDevlink>().WatchSessionsAsync(TestContext.CancellationToken).GetAsyncEnumerator())
        {
            do Assert.IsTrue(await sessions.MoveNextAsync());
            while (sessions.Current.Length < 2);
            CollectionAssert.AreEquivalent((string[])[Environment.MachineName, "laptop"], sessions.Current.Select(static session => session.Pc).ToArray());
        }

        await vm.Device.RemovePcAsync("laptop", TestContext.CancellationToken);
        await AssertDeniedAsync();
        Assert.IsTrue((await vm.Device.GetStatusAsync(TestContext.CancellationToken)).IsOnline);

        async Task<int?> GetProcessAsync() => (await second.Open<IServices>().ListAsync(TestContext.CancellationToken)).Single(static service => service.Id == "melody.devlink").ProcessId;

        async Task AssertDeniedAsync() =>
            Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => second.Open<IServices>().ListAsync(TestContext.CancellationToken))).Code);
    }

    [TestMethod]
    public async Task Strangers_do_not_disturb_the_PC()
    {
        // On Windows, QEMU serves 64 connections to a VM at the same time, and lets all others wait. These are 48.
        const int OpenContracts = 32, Strangers = 16;
        await using var vm = await MelodyVm.StartAsync(new());
        ServiceStatus before = await GetDevlinkAsync();
        using PcKey stranger = PcKey.LoadOrCreate(Path.Combine(VmTestFolder.Current.Path, "stranger"));

        // They all come at once, more than the 16 of one address that melody.devlink lets wait for their key. So some are refused, and try again.
        MelodyDevice[] devices = [.. Enumerable.Range(0, OpenContracts).Select(_ => new MelodyDevice(vm.Device.Device, VmTestFolder.Current.Key))];
        try
        {
            IServices[] services = [.. devices.Select(static device => device.Open<IServices>())];
            await Task.WhenAll(services.Select(static service => service.ListAsync()));

            using var end = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            int strangers = 0;
            Task[] flood = [.. Enumerable.Range(0, Strangers).Select(index => Task.Run(async () =>
            {
                while (!end.IsCancellationRequested)
                {
                    await DisturbAsync(vm, index % 3, stranger, end.Token);
                    Interlocked.Increment(ref strangers);
                }
            }))];

            var clock = Stopwatch.StartNew();
            var slowest = TimeSpan.Zero;
            int calls = 0;
            while (clock.Elapsed < TimeSpan.FromSeconds(8))
            {
                long start = Stopwatch.GetTimestamp();
                await services[calls++ % OpenContracts].ListAsync();
                slowest = TimeSpan.FromTicks(Math.Max(slowest.Ticks, Stopwatch.GetElapsedTime(start).Ticks));
            }
            await end.CancelAsync();
            await Task.WhenAll(flood);
            TestContext.WriteLine($"{strangers} strangers in {clock.Elapsed.TotalSeconds:0.0} s. Meanwhile, {calls} calls of the PC, the slowest in {slowest.TotalMilliseconds:0} ms.");
            Assert.IsGreaterThan(100, strangers);
        }
        finally
        {
            foreach (MelodyDevice device in devices) await device.DisposeAsync();
        }

        // It is the same process, which the kernel has not ended, and it lets the PC in again.
        await using var again = new MelodyDevice(vm.Device.Device, VmTestFolder.Current.Key);
        Assert.IsTrue((await again.GetStatusAsync(TestContext.CancellationToken)).IsOnline);
        ServiceStatus after = await GetDevlinkAsync();
        Assert.AreEqual((before.State, before.ProcessId, before.Restarts), (after.State, after.ProcessId, after.Restarts)); // The time changes when melody.time corrects the clock.

        async Task<ServiceStatus> GetDevlinkAsync() => (await vm.Device.Open<IServices>().ListAsync()).Single(static service => service.Id == "melody.devlink");
    }

    /// <summary>On macOS, each connection left a file open, also one whose handshake had failed. After about 400 of them, no other one got through.</summary>
    [TestMethod]
    public async Task Closed_connections_leave_nothing_behind()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Windows has no list of the open files of a process.");
        const int Rounds = 10, Clients = 32;
        await using var vm = await MelodyVm.StartAsync(new());
        await ConnectAsync();
        int before = CountFiles();
        for (int round = 0; round < Rounds; round++) await ConnectAsync();

        // Other tests run in this process too, and their files come and go. The framework of macOS closes its files a moment later.
        int after = CountFiles();
        for (var clock = Stopwatch.StartNew(); after - before > Clients && clock.Elapsed < TimeSpan.FromSeconds(5); after = CountFiles()) await Task.Delay(100, TestContext.CancellationToken);
        TestContext.WriteLine($"{before} open files before {Rounds * Clients} connections, and {after} after them.");
        Assert.IsLessThan(Rounds * Clients / 3, after - before);

        // All at once: the network of QEMU resets some of them, and the PC opens these again.
        async Task ConnectAsync()
        {
            MelodyDevice[] devices = [.. Enumerable.Range(0, Clients).Select(_ => new MelodyDevice(vm.Device.Device, VmTestFolder.Current.Key))];
            try
            {
                await Task.WhenAll(devices.Select(static device => device.Open<IServices>().ListAsync()));
            }
            finally
            {
                foreach (MelodyDevice device in devices) await device.DisposeAsync();
            }
        }

        static int CountFiles() => Directory.GetFileSystemEntries("/dev/fd").Length;
    }

    [TestMethod]
    public async Task A_release_image_has_no_door()
    {
        VmImage image = await VmImage.Release;
        UnixInMemoryFileSystem files = image.ReadFiles();
        Assert.IsFalse(files.TryGetEntry($"/usr/dotnet/shared/{ModuleFiles.AspNetCoreFramework}", out _), "ASP.NET Core is only for a development image.");
        using var content = new MemoryStream();
        ((UnixFile)files.GetEntry($"/melody/bin/gen-{image.GenerationId}/{BootPlan.FileName}")).Content.CopyTo(content);
        BootPlan plan = BootPlan.Parse(content.ToArray());
        Assert.IsFalse(plan.IsDevelopment);
        Assert.IsNull(plan.Find("melody.devlink"));
        Assert.IsNotNull(plan.Find("melody.network"), "The machine would be closed only because it has no network.");

        // It gets the pairing file as each VM does, and nothing uses it.
        await using var vm = await MelodyVm.StartAsync(new() { Image = image });
        await vm.Console.WaitForAsync("melody.network is ready");
        await vm.Console.WaitForAsync($"Confirmed active generation '{image.GenerationId}'");
        await AssertRefusedAsync(vm, SslProtocols.Tls13, VmTestFolder.Current.Key);
        await AssertRefusedAsync(vm, null, null);
        Assert.DoesNotContain("development image", vm.Console.Text);
    }

    /// <summary>Uses a connection as somebody who wants to keep the machine busy.</summary>
    /// <param name="vm">The machine.</param>
    /// <param name="way">0 to say nothing, 1 to send a lot that is no TLS, and 2 to show another key.</param>
    /// <param name="stranger">The other key.</param>
    /// <param name="cancellationToken">Ends it.</param>
    private static async Task DisturbAsync(MelodyVm vm, int way, PcKey stranger, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, vm.GetPort(KnownDevice.DefaultPort), cancellationToken);
            NetworkStream stream = client.GetStream();
            byte[] buffer = new byte[64 * 1024];
            if (way == 0)
            {
                await stream.CopyToAsync(Stream.Null, cancellationToken);
            }
            else if (way == 1)
            {
                buffer.AsSpan().Fill(0x16);
                while (true) await stream.WriteAsync(buffer, cancellationToken);
            }
            else
            {
                var tls = new SslStream(stream);
                try
                {
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = "somebody",
                        ClientCertificateContext = SslStreamCertificateContext.Create(stranger.Certificate, null, offline: true),
                        RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                    }, cancellationToken);
                    await tls.CopyToAsync(Stream.Null, cancellationToken);
                }
                finally
                {
                    EndTls(tls);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or SocketException or AuthenticationException or OperationCanceledException || IsClosedAfterHandshake(exception))
        {
            // The machine has closed the connection, or the test ends.
        }
    }

    /// <summary>Sends a request as somebody without the key, and gets no answer.</summary>
    /// <param name="vm">The machine.</param>
    /// <param name="protocol">The version of TLS, or <see langword="null"/> for plain HTTP.</param>
    /// <param name="key">The key that is shown, or <see langword="null"/> for none.</param>
    private async Task AssertRefusedAsync(MelodyVm vm, SslProtocols? protocol, PcKey? key)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20) * VmRun.Current.TimeoutFactor);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, vm.GetPort(KnownDevice.DefaultPort), timeout.Token);
        byte[] answer = new byte[4096];
        int length = 0;
        SslStream? tls = null;
        try
        {
            Stream stream = client.GetStream();
            if (protocol is { } version)
            {
                tls = new SslStream(stream);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "somebody",
                    EnabledSslProtocols = version,
                    ClientCertificateContext = key is null ? null : SslStreamCertificateContext.Create(key.Certificate, null, offline: true),
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }, timeout.Token);
            }
            await stream.WriteAsync("GET / HTTP/1.1\r\nHost: melody\r\n\r\n"u8.ToArray(), timeout.Token);
            for (int count = 1; count > 0 && length < answer.Length; length += count) count = await stream.ReadAsync(answer.AsMemory(length), timeout.Token);
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException || IsClosedAfterHandshake(exception))
        {
            TestContext.WriteLine($"{protocol?.ToString() ?? "HTTP"}, {(key is null ? "no key" : "a key")}: {exception.Message}");
        }
        finally
        {
            if (tls is not null) EndTls(tls);
        }
        Assert.DoesNotContain("HTTP", Encoding.ASCII.GetString(answer, 0, length));
    }

    private static void EndTls(SslStream tls)
    {
        if (OperatingSystem.IsMacOS()) MacOSTlsStream.End(tls);
        else tls.Dispose();
    }

    /// <summary>Tells whether the machine has closed the connection just at the end of the handshake. On macOS, .NET throws an exception of an internal type then, with the message "OSStatus -1".</summary>
    private static bool IsClosedAfterHandshake(Exception exception) => OperatingSystem.IsMacOS() && exception.GetType().Name == "SslException";
}
