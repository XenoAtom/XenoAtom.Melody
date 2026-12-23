// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The command <c>melody diagnostics</c>.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed class DiagnosticsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task ThePort_IsOpen_UntilCtrlC()
    {
        await using ToolHome home = await ToolHome.StartAsync(PairedMachine.UniqueName);
        home.Deploy.OpenTunnel = static async (_, _) =>
        {
            (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
            _ = service.ReceiveAsync(new byte[1].AsMemory()).AsTask().ContinueWith(_ => service.Dispose(), TaskScheduler.Default); // It ends with the tool.
            return PairedMachine.CreateDescriptor(own);
        };
        using var command = new Command(["diagnostics", "test.good", "--json"]);
        JsonElement open = JsonElement.Parse(await command.Output.ReadAsync().AsTask().WaitAsync(s_timeout));
        Assert.AreEqual((PairedMachine.UniqueName, "test.good"), (open.GetProperty("device").GetString(), open.GetProperty("service").GetString()));
        string port = open.GetProperty("diagnosticPort").GetString()!;
        Assert.EndsWith(",connect", port);
        await using Stream tool = await ConnectAsync(port[..^",connect".Length]);
        await UntilAsync(() => home.Deploy.Tunnels.Count == 2); // The first one was the question whether it is possible.

        await command.PressCtrlCAsync();
        Assert.AreEqual(0, await command.ExitCode.WaitAsync(s_timeout));
        Assert.AreEqual(0, await tool.ReadAsync(new byte[1]).AsTask().WaitAsync(s_timeout));
        Assert.IsFalse(OperatingSystem.IsWindows() ? Directory.EnumerateFiles(@"\\.\pipe\", $"{PairedMachine.UniqueName}.test.good").Any() : Directory.Exists(Path.GetDirectoryName(port)));
        await UntilAsync(() => home.Machine.Server.Tunnels.OpenCount == 0);
        Assert.IsNull((await home.Machine.Device.Open<IDevlink>().GetDeviceAsync()).Claim, "It has changed nothing.");
    }

    [TestMethod]
    public async Task AServiceOfTheImage_NeedsTheOption_WithoutAPerson()
    {
        await using ToolHome home = await StartWithoutDiagnosticsAsync();
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["diagnostics", "test.good"]);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.Contains("'--restart'", error);
        (exitCode, _, error) = await ToolHome.RunAsync(["diagnostics", "test.good", "--json"], input: "y\n", isTerminal: true);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("'--restart'", JsonElement.Parse(error).GetProperty("nextStep").GetString()!);
        Assert.IsEmpty(home.Deploy.Restarted);

        IDevlink devlink = home.Machine.Device.Open<IDevlink>();
        await devlink.ClaimAsync("somebody", 5);
        (exitCode, _, error) = await ToolHome.RunAsync(["diagnostics", "test.good", "--restart"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith($"{PairedMachine.UniqueName} is used by somebody", error);
        Assert.IsEmpty(home.Deploy.Restarted);

        using var command = new Command(["diagnostics", "test.good", "--restart", "--force"]);
        string text = await command.Output.ReadAsync().AsTask().WaitAsync(s_timeout);
        Assert.MatchesRegex($@"^The diagnostic port of test\.good on {PairedMachine.UniqueName} is open on this PC\. Ctrl\+C closes it\.\r?\n  dotnet-trace collect --diagnostic-port (\S+,connect)\r?\n  dotnet-counters monitor --diagnostic-port \1\r?\n$", text);
        Assert.AreEqual("test.good", home.Deploy.Restarted.Single());
        Assert.StartsWith("test.good has started again.", await command.Errors.ReadAsync());
        await command.PressCtrlCAsync();
        Assert.AreEqual(0, await command.ExitCode.WaitAsync(s_timeout));
    }

    [TestMethod]
    public async Task AServiceOfTheImage_StartsAgain_WhenThePersonSaysYes()
    {
        await using ToolHome home = await StartWithoutDiagnosticsAsync();
        foreach (string answer in (string[])["n\n", "\n", ""])
        {
            (int exitCode, _, string error) = await ToolHome.RunAsync(["diagnostics", "test.good"], answer, isTerminal: true);
            Assert.AreEqual(1, exitCode);
            Assert.EndsWith("Start it again? [y/N]\nNothing was changed.", error);
        }
        Assert.IsEmpty(home.Deploy.Restarted);

        using var command = new Command(["diagnostics", "test.good"], "y\n");
        await command.Output.ReadAsync().AsTask().WaitAsync(s_timeout);
        Assert.AreEqual("test.good", home.Deploy.Restarted.Single());
        await command.PressCtrlCAsync();
        Assert.AreEqual(0, await command.ExitCode.WaitAsync(s_timeout));

        // Without a question, there is nothing to answer.
        (int code, _, string message) = await ToolHome.RunAsync(["diagnostics", "no.such"], isTerminal: true);
        Assert.AreEqual(1, code);
        Assert.StartsWith("There is no service 'no.such'.", message);
    }

    /// <summary>Starts a machine whose service gets its diagnostics by a restart. Then each connection of a tool ends at once.</summary>
    private static async Task<ToolHome> StartWithoutDiagnosticsAsync()
    {
        ToolHome home = await ToolHome.StartAsync(PairedMachine.UniqueName);
        home.Deploy.OpenTunnel = async (request, _) =>
        {
            if (request.Service != "test.good") throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no service '{request.Service}'.");
            if (home.Deploy.Restarted.Count == 0) throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, "It has none.");
            (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
            service.Dispose();
            return PairedMachine.CreateDescriptor(own);
        };
        return home;
    }

    private static async Task<Stream> ConnectAsync(string address)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", address, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(s_timeout, CancellationToken.None);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(address));
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));
            await Task.Delay(10);
        }
    }

    /// <summary>A command that runs until Ctrl+C.</summary>
    private sealed class Command : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TextChannel _output = new(), _errors = new();

        /// <param name="arguments">The command.</param>
        /// <param name="answer">What the person at the terminal writes, or <see langword="null"/> without one.</param>
        public Command(string[] arguments, string? answer = null) =>
            ExitCode = Task.Run(() => MelodyTool.RunAsync(arguments, _output, _errors, _stop.Token, new StringReader(answer ?? ""), isTerminal: answer is not null));

        public Task<int> ExitCode { get; }

        public ChannelReader<string> Output => _output.Texts;

        public ChannelReader<string> Errors => _errors.Texts;

        public Task PressCtrlCAsync() => _stop.CancelAsync();

        public void Dispose()
        {
            _stop.Cancel();
            _stop.Dispose();
        }
    }

    /// <summary>Gives each text at once that somebody writes.</summary>
    private sealed class TextChannel : TextWriter
    {
        private readonly Channel<string> _texts = Channel.CreateUnbounded<string>();

        public ChannelReader<string> Texts => _texts.Reader;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string? value)
        {
            Console.Write(value);
            _texts.Writer.TryWrite(value ?? "");
        }

        public override void WriteLine(string? value) => Write($"{value}\n");
    }
}
