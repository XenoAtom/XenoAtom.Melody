// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Sdk.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The real <c>dotnet watch</c> of the SDK changes a service and an app that run on the machine.
/// </summary>
[TestClass]
public sealed partial class HotReloadTests : VmTest
{
    [TestMethod]
    public async Task dotnet_watch_changes_a_running_service()
    {
        string folder = Directory.CreateTempSubdirectory("melody-watch-").FullName;
        using var pc = new TcpListener(IPAddress.Loopback, 0);
        pc.Start();
        try
        {
            Task<MelodyPackages> packing = PackAsync(folder);

            // The machine reaches this PC, so only its sandbox can keep the service from it.
            await using var vm = await MelodyVm.StartAsync(new() { Network = VmNetwork.Full });
            string start = $$"""
                foreach ((string name, string address, int port) in new[] { ("the PC", "10.0.2.2", {{((IPEndPoint)pc.LocalEndpoint).Port}}), ("melody.devlink", "127.0.0.1", 7700), ("a free port", "127.0.0.1", 9) })
                {
                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(IPAddress.Parse(address), port, cancellationToken);
                        context.Log.Info($"It reaches {name}.");
                    }
                    catch (SocketException exception)
                    {
                        context.Log.Info($"It does not reach {name}: {exception.SocketErrorCode}.");
                    }
                }
                await using (var services = await context.Melody.OpenTransportAsync("melody.services", 1, cancellationToken))
                {
                    var answer = await services.ReceiveAsync(64 * 1024, cancellationToken);
                    context.Log.Info($"It asks for melody.services: {Encoding.UTF8.GetString(answer!.Value.Json.Span)}");
                }
                """;
            await using WatchedProject service = await WatchedProject.StartServiceAsync(await packing, start, TestContext.CancellationToken);
            try
            {
                int process = GetProcess(await service.WaitForAsync("says one", TestContext.CancellationToken));
                TimeSpan[] times =
                [
                    await ChangeAsync(service, "the body of a method", "return \"one\";", "return \"two\";", "says two", process),
                    await ChangeAsync(service, "an await and a local variable", "return \"two\";", "string text = \"three\";\n        await Task.Delay(2);\n        return text;", "says three", process),
                    await ChangeAsync(service, "the body again", "\"three\"", "\"four\"", "says four", process),
                ];

                // One second is the goal for each of them. The other tests of this PC can hold up a change, but not for as long as a new process takes.
                Assert.IsLessThan(TimeSpan.FromSeconds(1) * VmRun.Current.TimeoutFactor, times.Min());
                Assert.IsLessThan(TimeSpan.FromSeconds(3) * VmRun.Current.TimeoutFactor, times.Max());

                // .NET cannot do this to a running program.
                (string line, TimeSpan time) = await service.ChangeAsync("(ServiceContext context) : IServiceStart", "(ServiceContext context) : IServiceStart, INothing", "says four", TestContext.CancellationToken);
                TestContext.WriteLine($"An edit that needs a new process: {time.TotalMilliseconds:0} ms");
                Assert.AreNotEqual(process, GetProcess(line));
                foreach (string name in new[] { "the PC", "melody.devlink", "a free port" }) Assert.Contains($"It does not reach {name}: AccessDenied.", string.Join('\n', service.GetLines(name)));
                Assert.IsFalse(pc.Pending());
                Assert.Contains($"{WatchedProject.ServiceId} may not open this contract.", service.GetLines("It asks for melody.services")[0]);
            }
            finally
            {
                TestContext.WriteLine(service.Output);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task A_lost_connection_does_no_harm()
    {
        // Only the service sees its network: the end of the agent, which is a socket of IPv6, and the one of System. The states are 1 for a connection and A for a socket that listens.
        const string TellSockets = """
            async Task TellSocketsAsync()
            {
                for (int last = -1; !context.Stopping.IsCancellationRequested; await Task.Delay(20, context.Stopping))
                {
                    int count = new[] { "tcp", "tcp6" }.Sum(static name => File.ReadLines($"/proc/self/net/{name}").Skip(1).Count(static line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[3] is "01" or "0A"));
                    if (count != last) context.Log.Info($"It sees {last = count} open sockets.");
                }
            }
            _ = TellSocketsAsync();
            """;
        string folder = Directory.CreateTempSubdirectory("melody-watch-").FullName;
        try
        {
            Task<MelodyPackages> packing = PackAsync(folder);
            await using var vm = await MelodyVm.StartAsync(new() { Network = VmNetwork.Full });
            int process;
            WatchedProject service = await WatchedProject.StartServiceAsync(await packing, TellSockets, TestContext.CancellationToken);
            await using (service)
            {
                process = GetProcess(await service.WaitForAsync("says one", TestContext.CancellationToken));
                await ChangeAsync(service, "the body of a method", "return \"one\";", "return \"two\";", "says two", process);
                Assert.EndsWith("It sees 2 open sockets.", service.GetLines("open sockets")[^1], "Both ends of the connection, and no port.");
            }

            // It was killed with 'melody run', so nobody has told the machine. Neither System nor melody.devlink keeps a socket of this service.
            await RetryAsync("the end of the connection", async cancellationToken =>
            {
                string last = (await ReadAsync(cancellationToken)).Last(static text => text.EndsWith("open sockets.", StringComparison.Ordinal));
                return (last == "It sees 0 open sockets.", last);
            });

            // The service still answers, and it would write its text again if it had lost the change.
            var services = vm.Device.Open<IServices>();
            ServiceStatus status = (await services.ListAsync(TestContext.CancellationToken)).Single(static status => status.Id == WatchedProject.ServiceId);
            Assert.AreEqual(ServiceState.Ready, status.State);
            Assert.AreEqual(process, status.ProcessId);
            Assert.EndsWith("says two", (await ReadAsync(TestContext.CancellationToken)).Last(static text => text.Contains(" says ", StringComparison.Ordinal)));

            await using WatchedProject again = service.StartAgain();
            int next = GetProcess(await again.WaitForAsync("says two", TestContext.CancellationToken));
            Assert.AreNotEqual(process, next);
            await ChangeAsync(again, "the next version", "return \"two\";", "return \"three\";", "says three", next);
            Assert.IsNull((await services.ExplainAsync(WatchedProject.ServiceId, TestContext.CancellationToken)).LastFailure);

            async Task<string[]> ReadAsync(CancellationToken cancellationToken) =>
                [.. (await vm.Device.ReadLogAsync(new LogQuery(Component: WatchedProject.ServiceId), cancellationToken)).Select(static entry => entry.Text)];
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task dotnet_watch_changes_an_app()
    {
        const string Demo = "melody.demo";
        string folder = Directory.CreateTempSubdirectory("melody-watch-").FullName;
        try
        {
            Task<MelodyPackages> packing = PackAsync(folder);
            await using var vm = await MelodyVm.StartAsync(new());
            await using WatchedProject app = await WatchedProject.StartDemoAsync(await packing, TestContext.CancellationToken);
            try
            {
                await WaitForFrontAsync(vm, Demo);
                var services = vm.Device.Open<IServices>();
                int? process = (await GetStatusAsync(services, Demo, TestContext.CancellationToken)).ProcessId;

                // It draws each image with this method, so the next one has the color.
                await ChangeAsync("s_background)", "new RgbaFloat(1f, 0f, 0f, 1f))", 0xFF0000);
                await ChangeAsync("new RgbaFloat(1f, 0f, 0f, 1f))", "new RgbaFloat(0f, 1f, 0f, 1f))", 0x00FF00);
                Assert.AreEqual(process, (await GetStatusAsync(services, Demo, TestContext.CancellationToken)).ProcessId, "The app has started again.");

                // Somebody closes it, and works on. Until dotnet watch waits, it would give a change to the process that ends.
                await vm.PressKeysAsync("esc");
                await app.WaitForAsync($"{Demo} has ended.", TestContext.CancellationToken);
                await app.WaitForAsync("Waiting for a file to change", TestContext.CancellationToken);
                await ChangeAsync("new RgbaFloat(0f, 1f, 0f, 1f))", "new RgbaFloat(0f, 0f, 1f, 1f))", 0x0000FF);
                ServiceExplanation now = await services.ExplainAsync(Demo, TestContext.CancellationToken);
                Assert.AreNotEqual(process, now.Status.ProcessId);
                Assert.IsNull(now.LastFailure);
            }
            finally
            {
                TestContext.WriteLine(app.Output);
            }

            async Task ChangeAsync(string old, string replacement, int color)
            {
                (long saved, _) = await app.SaveAsync(old, replacement, TestContext.CancellationToken);
                await RetryAsync($"the color {color:X6}", async _ => (await vm.ScreenshotAsync() is var screen && screen.Corner == color, $"{screen.Corner:X6}"));
                TestContext.WriteLine($"The color {color:X6} was on the screen after {Stopwatch.GetElapsedTime(saved).TotalMilliseconds:0} ms");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private Task<MelodyPackages> PackAsync(string folder)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        return MelodyPackages.PackAsync(folder, Path.Combine(VmRun.Current.RepositoryRoot, "src", "XenoAtom.Melody.slnx"), configuration, TestContext.CancellationToken);
    }

    private async Task<TimeSpan> ChangeAsync(WatchedProject service, string what, string old, string replacement, string text, int process)
    {
        (string line, TimeSpan time) = await service.ChangeAsync(old, replacement, text, TestContext.CancellationToken);
        TestContext.WriteLine($"A change of {what}: {time.TotalMilliseconds:0} ms");
        Assert.AreEqual(process, GetProcess(line), "The service has started again.");
        return time;
    }

    private static int GetProcess(string line) => int.Parse(ProcessNumber.Match(line).Groups[1].ValueSpan, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"process (\d+) says")]
    private static partial Regex ProcessNumber { get; }
}
