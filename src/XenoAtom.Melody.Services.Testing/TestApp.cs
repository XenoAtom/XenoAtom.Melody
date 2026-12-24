// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>An app that a test plays: the thread that answers System, and the end that System has on a real machine.</summary>
internal sealed class TestApp
{
    private const int MaxAttachments = 16;

    private readonly TestPlatform _platform;
    private readonly TestOutput _output;
    private readonly AppHost _host;
    private readonly JsonRpcConnection _control;
    private readonly string _stateDirectory = Directory.CreateTempSubdirectory("melody-test-app-").FullName;

    internal TestApp(TestPlatform platform, TestDescriptors descriptors, TestOutput output, ServiceLoop machineLoop, IMelodySystem system, string id)
    {
        _platform = platform;
        _output = output;
        ServiceLoop loop = output.StartLoop(id);
        (IJsonRpcTransport own, OwnedFd other) = descriptors.CreatePair(MaxAttachments);
        _host = new AppHost(loop, platform.CreateTransport(loop, other, MaxAttachments), platform);
        _control = new JsonRpcConnection(own, new JsonRpcOptions
        {
            Context = machineLoop,
            IsTracingEnabled = false,
            OnFailure = failure => platform.Report("test machine", Logging.LogLevel.Error, $"{failure.Method} failed.", failure.Exception),
        });
        _control.Serve(system);
        Contract = _control.GetClient<IMelodyProcess>();
    }

    internal IMelodyProcess Contract { get; }

    internal async Task<MelodyClient> StartAsync(string id, string[] contracts)
    {
        // The methods that a connection calls run in the context in which it was started.
        _output.Follow();
        _control.Start();
        Task<MelodyClient> connected = _host.ConnectAsync();
        await Contract.StartAsync(new StartInfo(id, "1.0.0", IsDevelopment: true, _stateDirectory, contracts, []), CancellationToken.None).ConfigureAwait(false);
        return await connected.ConfigureAwait(false);
    }

    /// <summary>Tells the app to stop, and does not wait for it.</summary>
    internal async Task StopAsync()
    {
        if (_host.Ended.IsCompleted) return;
        try
        {
            await Contract.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
        {
            // It has ended meanwhile.
        }
    }

    internal async Task EndAsync()
    {
        await _host.DisposeClientAsync().ConfigureAwait(false);
        await _control.CloseAsync().ConfigureAwait(false);
        await _platform.CrashAsync().ConfigureAwait(false);
        Directory.Delete(_stateDirectory, recursive: true);
    }
}
