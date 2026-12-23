// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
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
/// The way of the paired PC into a machine.
/// </summary>
[TestClass]
public sealed class DevlinkTests : VmTest
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("2020-01-01")] // Of a machine without a battery. The key counts, not the dates of its certificate.
    public async Task Only_the_paired_PC_gets_in(string? date)
    {
        await using var vm = await MelodyVm.StartAsync(new() { StartTime = date is null ? null : DateTimeOffset.Parse($"{date}T00:00:00Z") });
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
        Assert.DoesNotContain("development image", await vm.LogsAsync());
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
        try
        {
            Stream stream = client.GetStream();
            if (protocol is { } version)
            {
                var tls = new SslStream(stream);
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
        catch (Exception exception) when (exception is IOException or AuthenticationException)
        {
            TestContext.WriteLine($"{protocol?.ToString() ?? "HTTP"}, {(key is null ? "no key" : "a key")}: {exception.Message}");
        }
        Assert.DoesNotContain("HTTP", Encoding.ASCII.GetString(answer, 0, length));
    }
}
