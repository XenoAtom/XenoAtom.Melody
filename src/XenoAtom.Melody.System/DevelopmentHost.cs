// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What <see cref="DevelopmentHost"/> needs.</summary>
internal sealed record DevelopmentHostOptions
{
    /// <summary>Gets the parameters of the kernel.</summary>
    internal required BootConfig Config { get; init; }

    /// <summary>Gets the generation that runs.</summary>
    internal required string GenerationId { get; init; }

    /// <summary>Gets what lists the services.</summary>
    internal required Func<CancellationToken, Task<ServiceStatus[]>> ListServices { get; init; }

    /// <summary>Gets what reads the messages of a boot as text: the boot (0 for this one, -1 for the one before), whether to leave out the messages below a warning, and the maximum number of messages.</summary>
    internal required Func<int, bool, int, CancellationToken, Task<string>> ReadLog { get; init; }

    /// <summary>Gets what compiles a project of the sources of the machine, or <see langword="null"/> when the machine compiles nothing. After a success, the host ends with <see cref="SystemEnd.Restart"/> if the PC wants to start the result.</summary>
    internal Func<string?, CancellationToken, Task<GuestRebuildResult>>? Compile { get; init; }

    /// <summary>Gets what writes the other copy of the system: the disk with the new version, and the kernel parameters to add. After a success, the host ends with <see cref="SystemEnd.Reboot"/>.</summary>
    internal required Func<string, string?, CancellationToken, Task<GuestUpdateResult>> Update { get; init; }

    /// <summary>Gets the folder of the sources that a PC sends.</summary>
    internal string SourceFolder { get; init; } = "/melody/src";

    /// <summary>Gets what opens the port to the PC, or <see langword="null"/> for the serial port of the machine.</summary>
    internal Func<Stream>? OpenPort { get; init; }

    /// <summary>Gets what tests the SDK, or <see langword="null"/> when the image has none.</summary>
    internal DotNetSelfTestService? SdkTest { get; init; }
}

/// <summary>
/// What System does beside the services in the normal mode: it answers a PC over the development channel (<see cref="GuestDevChannelHost"/>), and tests the SDK of an image that has one.
/// </summary>
internal sealed class DevelopmentHost : SystemHostBase
{
    // Without a PC, the port has always an end of the stream to read.
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(50);

    private static readonly Logger Log = LogManager.GetLogger("dev-channel");

    private readonly DevelopmentHostOptions _options;
    private readonly GuestDevChannelHost _channel;
    private volatile ResponseStream? _stream;
    private volatile string? _sdkState;

    /// <summary>Creates the host.</summary>
    internal DevelopmentHost(DevelopmentHostOptions options)
    {
        _options = options;
        _channel = new GuestDevChannelHost(new GuestDevChannelHostOptions
        {
            DevChannelEnabled = options.Config.DevChannelEnabled,
            SourceRootDirectory = options.SourceFolder,
            InspectHandler = InspectAsync,
            LogsHandler = async (boot, warningsOnly, count, cancellationToken) => new GuestLogsResult(await options.ReadLog(boot, warningsOnly, count, cancellationToken).ConfigureAwait(false)),
            RebuildHandler = RebuildAsync,
            UpdateHandler = UpdateAsync,
        });
    }

    /// <inheritdoc />
    internal override string Work => "the development channel";

    /// <inheritdoc />
    private protected override Task WorkAsync(CancellationToken cancellationToken) => Task.WhenAll(ServeAsync(cancellationToken), TestSdkAsync(cancellationToken));

    /// <summary>Serves one PC after the other, until the host ends.</summary>
    private async Task ServeAsync(CancellationToken cancellationToken)
    {
        if (!_options.Config.DevChannelEnabled) return;
        Func<Stream>? open = _options.OpenPort;
        if (open is null && LinuxDevChannelStream.FindDevice(GuestDevChannelHostOptions.DefaultVirtioPortPath) is { } device) open = () => LinuxDevChannelStream.Open(device);
        if (open is null)
        {
            Log.Info($"The machine has no port '{GuestDevChannelHostOptions.DefaultVirtioPortPath}', so no PC can connect to the development channel.");
            return;
        }

        while (true)
        {
            try
            {
                await using Stream port = open();
                Log.Info("A PC can connect to the development channel.");
                _stream = new ResponseStream(port);
                while (true)
                {
                    await _channel.ServeStreamAsync(_stream, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(s_retryDelay, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or LinuxException)
            {
                Log.Warn($"The port of the development channel is opened again: {exception.Message}");
                await Task.Delay(s_retryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<GuestInspectResult> InspectAsync(bool includeUiTree, CancellationToken cancellationToken)
    {
        List<GuestServiceInfo> services = [new("melody.system", "running", Environment.ProcessId)];
        foreach (ServiceStatus service in await _options.ListServices(cancellationToken).ConfigureAwait(false)) services.Add(new(service.Id, service.State.ToString(), service.ProcessId));
        if (_sdkState is { } state) services.Add(new("melody.selftest", state, null));
        return new GuestInspectResult(GuestDevChannelHost.ProtocolVersion, _options.GenerationId, Display: null, services, UiTree: null);
    }

    /// <summary>Compiles the sources of the machine. The PC has the answer before the result starts.</summary>
    private async Task<GuestRebuildResult> RebuildAsync(string? target, bool restartAfterBuild, CancellationToken cancellationToken)
    {
        Log.Info($"A PC asks to build '{target ?? SystemCompiler.Target}' (restart: {restartAfterBuild}).");
        if (_options.Compile is not { } compile) return new GuestRebuildResult(Succeeded: false, _options.GenerationId, DurationMs: 0, "This machine compiles nothing. It needs melody.mode=selfhost, the sources and an SDK.");
        GuestRebuildResult result = await compile(target, cancellationToken).ConfigureAwait(false);
        if (result is { Succeeded: true, Generation: { } generation } && restartAfterBuild) _stream?.AfterSuccessfulResponse(() => RequestShutdown(SystemEnd.Restart, generation));
        return result;
    }

    private async Task<GuestUpdateResult> UpdateAsync(string disk, string? extraArguments, CancellationToken cancellationToken)
    {
        GuestUpdateResult result = await _options.Update(disk, extraArguments, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded) _stream?.AfterSuccessfulResponse(() => RequestShutdown(SystemEnd.Reboot));
        return result;
    }

    private async Task TestSdkAsync(CancellationToken cancellationToken)
    {
        if (_options.SdkTest is not { } test) return;
        _sdkState = "running";
        _sdkState = (await test.RunAsync(cancellationToken).ConfigureAwait(false)).Summary;
    }

    /// <summary>The stream to the PC. It calls something back after a complete answer that reports a success, so that the PC gets this answer before the host ends.</summary>
    private sealed class ResponseStream(Stream inner) : Stream
    {
        private Action? _afterResponse;
        private bool _hasSuccess;

        internal void AfterSuccessfulResponse(Action callback)
        {
            _afterResponse = callback;
            _hasSuccess = false;
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);

            // GuestDevChannelHost writes a length of 4 bytes and then one JSON text. It replaces an answer that is too long by an error.
            if (_afterResponse is null || buffer.Length == 4) return;
            using var document = JsonDocument.Parse(buffer);
            JsonElement root = document.RootElement;
            _hasSuccess = root.TryGetProperty("ok", out JsonElement ok) && ok.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("payload", out JsonElement payload) && payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("succeeded", out JsonElement succeeded) && succeeded.ValueKind == JsonValueKind.True;
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            await inner.FlushAsync(cancellationToken).ConfigureAwait(false);
            Action? callback = _afterResponse;
            _afterResponse = null;
            if (_hasSuccess) callback?.Invoke();
        }
    }
}
