// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>One run of the service: its loop and its host, and the end that System has on a real machine.</summary>
internal sealed class TestProcess
{
    private const int MaxAttachments = 16;

    private readonly TestPlatform _platform;
    private readonly TestOutput _output;
    private readonly ServiceLoop _loop;
    private readonly JsonRpcConnection _control;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TestProcess(MelodyServiceInfo service, TestPlatform platform, TestDescriptors descriptors, TestOutput output, ServiceLoop machineLoop, IMelodySystem system, Action<TestProcess> onEnded)
    {
        _platform = platform;
        _output = output;
        _loop = output.StartLoop(service.Id);
        (IJsonRpcTransport own, OwnedFd other) = descriptors.CreatePair(MaxAttachments);
        Host = new ServiceHost(service, _loop, platform.CreateTransport(_loop, other, MaxAttachments), platform);
        _control = new JsonRpcConnection(own, new JsonRpcOptions
        {
            Context = machineLoop,
            IsTracingEnabled = false,
            OnFailure = failure => platform.Report("test machine", Logging.LogLevel.Error, $"{failure.Method} failed.", failure.Exception),
        });
        _control.Serve(system);
        Contract = _control.GetClient<IMelodyProcess>();
        Ended = ObserveEndAsync(onEnded);
    }

    internal ServiceHost Host { get; }

    internal IMelodyProcess Contract { get; }

    /// <summary>Gets the end of the service after the machine has reset its process-owned state.</summary>
    internal Task<Exception?> Ended { get; }

    /// <summary>Gets a task that ends when the service is ready, or when it can never be.</summary>
    internal Task Ready => _ready.Task;

    /// <summary>Starts the service.</summary>
    /// <param name="info">What System tells it. Its settings can have old ones that the service has to convert.</param>
    /// <param name="schemas">The schema of each group of settings.</param>
    /// <param name="getSecret">Gets the text of a password by its number.</param>
    internal async Task StartAsync(StartInfo info, Dictionary<string, SettingsSchema> schemas, Func<int, string> getSecret)
    {
        // The methods that a connection calls run in the context in which it was started.
        _output.Follow();
        try
        {
            Host.Start();
            _control.Start();

            // System asks before the start too. It would then leave out what the service cannot convert or refuses, but a test wants to know it.
            var settings = new Dictionary<string, string>();
            foreach (MelodySettingsInfo group in Host.Service.Settings)
            {
                // System must be able to fall back to the defaults, even when this test supplies every value.
                SettingProblem[] problems = await Contract.CheckSettingsAsync(group.Name, "{}", CancellationToken.None).ConfigureAwait(false);
                if (problems.Length > 0) throw new ArgumentException($"The service '{info.Id}' does not accept the defaults of {group.Type.Name}: {string.Join(" ", problems.AsEnumerable())}", "options");

                SettingsSchema schema = schemas[group.Name];
                JsonObject values = JsonNode.Parse(await ConvertAsync(group, schema, info.Settings[group.Name]).ConfigureAwait(false))!.AsObject();
                settings.Add(group.Name, SettingsLayers.RevealSecrets(schema, values, getSecret).ToJsonString());
                if (values.Count == 0) continue;
                problems = await Contract.CheckSettingsAsync(group.Name, SettingsLayers.HideSecrets(schema, values).ToJsonString(), CancellationToken.None).ConfigureAwait(false);
                if (problems.Length > 0) throw new ArgumentException($"The service '{info.Id}' does not accept the settings {group.Type.Name}: {string.Join(" ", problems.AsEnumerable())}", "options");
            }
            TestMachine.VerifySize(info.Id, settings);
            await Contract.StartAsync(info with { Settings = settings }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is JsonRpcException || _loop.Ended.IsCompleted)
        {
            // A crash can come before the start, and then the connection refuses to start.
            // In the same process, the test can see the exception itself, with its stack.
            await Task.WhenAny(Ended, _loop.Ended).ConfigureAwait(false);
            if (!Ended.IsCompleted) throw new InvalidOperationException($"The service '{info.Id}' cannot start: it was started again meanwhile.", exception);
            Exception reason = Ended.Result ?? exception;
            _loop.Stop();
            throw new InvalidOperationException($"The service '{info.Id}' cannot start: {reason.Message}", reason);
        }
        finally
        {
            _ready.TrySetResult();
        }
    }

    /// <summary>Lets the service convert its old settings, by the rule of System.</summary>
    /// <returns>The values without old settings.</returns>
    /// <exception cref="ArgumentException">The service cannot convert them.</exception>
    internal async Task<string> ConvertAsync(MelodySettingsInfo group, SettingsSchema schema, string values)
    {
        var layer = new SettingsLayer(SettingsLayers.Machine, JsonNode.Parse(values)!.AsObject());
        var converted = new List<(SettingConversion Conversion, JsonNode? Value)>();
        foreach (SettingMember member in schema.Root.Members)
        {
            if (SettingsLayers.FindConversion(schema, member.Name, layer) is not { } conversion) continue;
            string message = $"The service '{Host.Service.Id}' cannot convert {conversion.Old} of {group.Type.Name} to '{member.Name}'.";
            string answer;
            try
            {
                answer = await Contract.ReplaceSettingsAsync(group.Name, conversion.Values, CancellationToken.None).ConfigureAwait(false);
            }
            catch (JsonRpcException exception) when (!Ended.IsCompleted)
            {
                throw new ArgumentException($"{message} {exception.Message}", "options", exception);
            }
            if (SettingsLayers.ReadConverted(schema, member.Name, answer, out JsonNode? value) is { } problem) throw new ArgumentException($"{message} {problem}", "options");
            converted.Add((conversion, value));
        }
        return converted.Count == 0 ? values : SettingsLayers.Replace(schema, [layer], converted)[0].Values.ToJsonString();
    }

    internal async Task StopAsync()
    {
        try
        {
            if (!Ended.IsCompleted) await Contract.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (JsonRpcException exception)
        {
            Exception reason = await Ended.ConfigureAwait(false) ?? exception;
            throw new InvalidOperationException($"The service '{Host.Service.Id}' failed while it stopped: {reason.Message}", reason);
        }
        finally
        {
            await EndAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Ends the thread in the middle of what it does, and then all connections, without a word to anybody.</summary>
    internal async Task CrashAsync()
    {
        _loop.Abort();
        await _loop.Ended.ConfigureAwait(false);
        await _platform.CrashAsync().ConfigureAwait(false);
        await _control.CloseAsync().ConfigureAwait(false);
        _ready.TrySetResult();
    }

    private async Task EndAsync()
    {
        await Ended.ConfigureAwait(false);
        await _control.CloseAsync().ConfigureAwait(false);
        _loop.Stop();
        await _loop.Ended.ConfigureAwait(false);
    }

    private async Task<Exception?> ObserveEndAsync(Action<TestProcess> onEnded)
    {
        Exception? failure = await Host.Ended.ConfigureAwait(false);
        onEnded(this);
        return failure;
    }
}
