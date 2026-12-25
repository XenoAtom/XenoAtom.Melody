// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.JsonRpc;
using XenoAtom.JsonRpc.Generated;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A service that uses other values of its settings while it runs, from its own point of view.</summary>
[TestClass]
public sealed class LiveSettingsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    private static readonly LampSettings s_before = new() { Color = "red", Password = new Secret("hunter2-Zq8") };

    [TestMethod]
    public void OnlyALiveGroup_HasTheMark()
    {
        Assert.IsTrue(ReadSchema("sample.lamp").IsLive);
        Assert.IsFalse(ReadSchema("sample.lamp.switch").IsLive);
        Assert.IsTrue(new MelodySettingsAttribute("sample.lamp", SettingRisk.None) { IsLive = true }.IsLive);

        static SettingsSchema ReadSchema(string name)
        {
            JsonRpcGeneratedFileAttribute file = typeof(LiveSettingsTests).Assembly.GetCustomAttributes<JsonRpcGeneratedFileAttribute>().Single(file => file.Path == $"{name}.schema.json");
            using JsonDocument document = JsonDocument.Parse(file.Content);
            return SettingsSchema.Parse(document.RootElement);
        }
    }

    [TestMethod]
    public async Task Service_UsesOtherValuesWhileItRuns()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        ServiceContext context = lamp.Service.Context;
        Task before = context.SettingsSaved;
        await lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" });
        Assert.AreEqual("red blue", string.Join(' ', lamp.Service.Colors));
        Assert.IsTrue(lamp.Service.WasOnLoop);

        // The process has the password since its start.
        Assert.AreEqual("hunter2-Zq8", lamp.Service.Password);
        LampSettings now = context.GetSettings<LampSettings>();
        Assert.AreEqual(("blue", "hunter2-Zq8"), (now.Color, now.Password!.Reveal()));

        Task saved = context.SettingsSaved;
        Assert.IsTrue(before.IsCompletedSuccessfully);
        Assert.IsFalse(saved.IsCompleted);
        await lamp.Machine.SaveSettingsAsync();
        await saved.WaitAsync(s_timeout);
        await lamp.Machine.RestartAsync();
        Assert.AreEqual("blue", string.Join(' ', lamp.Service.Colors));
    }

    [TestMethod]
    public async Task ValuesThatNobodyConfirms_GoBackWhileTheServiceRuns()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        LampService service = lamp.Service;
        await lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" });
        Task trial = service.Context.SettingsSaved;
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lamp.Machine.UseSettingsAsync(s_before with { Color = "green" }));
        Assert.AreEqual("The change before this one is not saved yet. A test saves it with SaveSettingsAsync.", exception.Message);

        await lamp.Machine.UseSettingsAsync(s_before);
        Assert.AreEqual("red blue red", string.Join(' ', service.Colors));
        await service.Context.SettingsSaved.WaitAsync(s_timeout);
        Assert.IsFalse(trial.IsCompleted, "These values were never saved.");
        Assert.AreSame(service, lamp.Service);

        // Nothing changes, so nobody tells the service.
        await lamp.Machine.UseSettingsAsync(s_before);
        Assert.HasCount(3, service.Colors);
    }

    /// <summary>What nobody has set has its default, so the same values can be written in two ways.</summary>
    [TestMethod]
    public async Task DefaultValues_AreTheOnesFromBefore()
    {
        LampService? service = null;
        await using TestMachine machine = await TestMachine.StartAsync<LampService>(new TestMachineOptions(), context => service = new LampService(context.GetSettings<LampSettings>(), context.GetSettings<LampSwitch>(), context));
        await machine.UseSettingsAsync(new LampSettings());
        await machine.UseSettingsAsync(new LampSettings { Color = "blue" });
        await machine.UseSettingsAsync(new LampSettings());
        Assert.AreEqual("white blue white", string.Join(' ', service!.Colors));
        await service.Context.SettingsSaved.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task ServiceThatCannotUseTheValues_SaysWhy()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        lamp.Service.OnUse = static (settings, _) => settings.Color == "blue" ? throw new FormatException("There is no blue light.") : Task.CompletedTask;
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" }));
        Assert.AreEqual("The service 'sample.lamp' cannot use the settings LampSettings: There is no blue light.", exception.Message);
        Assert.AreEqual(("red blue red", "red"), (string.Join(' ', lamp.Service.Colors), lamp.Service.Context.GetSettings<LampSettings>().Color));
        await lamp.Service.Context.SettingsSaved.WaitAsync(s_timeout);
        await lamp.Machine.UseSettingsAsync(s_before with { Color = "green" });
    }

    [TestMethod]
    public async Task RefusalMessage_IsNotLogged()
    {
        var log = new List<string>();
        await using Lamp lamp = await Lamp.StartAsync(output: log.Add);
        lamp.Service.OnUse = static (settings, _) => settings.Color == "blue" ? throw new FormatException("Private detail 8a3d.") : Task.CompletedTask;
        InvalidOperationException refusal = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" }));
        Assert.Contains("Private detail 8a3d.", refusal.Message);
        Assert.IsTrue(log.Exists(static item => item.Contains("FormatException")));
        Assert.IsFalse(log.Exists(static item => item.Contains("8a3d")));
    }

    [TestMethod]
    public async Task NonLiveGroup_DoesNotChangeTheContext()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        ServiceContext context = lamp.Service.Context;
        Task saved = context.SettingsSaved;
        Assert.IsNotNull(await lamp.Machine.Process.UseSettingsAsync("sample.lamp.switch", """{"isOn":false}""", default));
        Assert.IsTrue(context.GetSettings<LampSwitch>().IsOn);
        Assert.AreSame(saved, context.SettingsSaved);
    }

    [TestMethod]
    public async Task LiveChange_CannotBeSavedBeforeTheAnswer()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        TaskCompletionSource entered = new(), release = new();
        lamp.Service.OnUse = (_, _) =>
        {
            entered.SetResult();
            return release.Task;
        };
        Task change = lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" });
        await entered.Task.WaitAsync(s_timeout);
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(lamp.Machine.SaveSettingsAsync);
        }
        finally
        {
            release.SetResult();
            await change.WaitAsync(s_timeout);
        }
        Assert.IsFalse(lamp.Service.Context.SettingsSaved.IsCompleted);
    }

    [TestMethod]
    public async Task FailedRollback_RestartsWithSavedSettings()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        LampService first = lamp.Service;
        first.OnUse = static (_, _) => throw new FormatException("No light.");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" }));
        Assert.AreNotSame(first, lamp.Service);
        Assert.AreEqual("red", lamp.Service.Context.GetSettings<LampSettings>().Color);
    }

    [TestMethod]
    public async Task FailedOwnChange_UsesTheOldLiveValues()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        LampService first = lamp.Service;
        first.OnUse = static (settings, _) => settings.Color == "blue" ? throw new FormatException("No blue.") : Task.CompletedTask;
        await Assert.ThrowsExactlyAsync<FormatException>(() => first.Context.ChangeSettingsAsync<LampSettings>(new(SettingEdit.Set("color", "blue")), first.UseSettingsAsync));
        Assert.AreSame(first, lamp.Service);
        Assert.AreEqual("red blue red", string.Join(' ', first.Colors));
        Assert.IsTrue(first.Context.SettingsSaved.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task FailedOwnRollback_CannotBeSaved()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        LampService first = lamp.Service;
        first.OnUse = static (_, _) => throw new FormatException("No light.");
        await Assert.ThrowsExactlyAsync<FormatException>(() => first.Context.ChangeSettingsAsync<LampSettings>(new(SettingEdit.Set("color", "blue")), first.UseSettingsAsync));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(lamp.Machine.SaveSettingsAsync);
        await lamp.Machine.RestartAsync();
        Assert.AreEqual("red", lamp.Service.Context.GetSettings<LampSettings>().Color);
    }

    [TestMethod]
    public async Task TestMachine_IgnoresAnAnswerAfterTheLiveDeadline()
    {
        var time = new FakeTimeProvider();
        await using Lamp lamp = await Lamp.StartAsync(time);
        TaskCompletionSource entered = new(), release = new();
        lamp.Service.OnUse = (settings, _) =>
        {
            if (settings.Color != "blue") return Task.CompletedTask;
            entered.SetResult();
            return release.Task;
        };
        Task change = lamp.Machine.UseSettingsAsync(s_before with { Color = "blue" });
        await entered.Task.WaitAsync(s_timeout);
        time.Advance(TimeSpan.FromSeconds(10));
        release.SetResult();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => change.WaitAsync(s_timeout));
        Assert.AreEqual("red blue red", string.Join(' ', lamp.Service.Colors));
    }

    [TestMethod]
    public async Task WhatNoMachineDoes_IsAnError()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        await AssertAsync("The settings LampSwitch are not live.", new LampSwitch { IsOn = false });
        await AssertAsync("does not get the settings ProbeCards", new ProbeCards());
        await AssertAsync("The settings LampSettings have another password than before.", s_before with { Password = new Secret("another-52d8") });
        await AssertAsync("The settings LampSettings have another password than before.", s_before with { Password = null });
        await AssertAsync("The settings LampSettings have another password than before.", s_before with { Account = "other" });
        await AssertAsync("A machine does not accept the settings LampSettings: color: This must have at most 10 characters.", s_before with { Color = "ultraviolet" });
        await AssertAsync("The service 'sample.lamp' does not accept the settings LampSettings: color: This is no color.", s_before with { Color = "none" });
        Assert.AreEqual("red", string.Join(' ', lamp.Service.Colors));

        async Task AssertAsync(string message, object settings) => Assert.Contains(message, (await Assert.ThrowsExactlyAsync<ArgumentException>(() => lamp.Machine.UseSettingsAsync(settings))).Message);
    }

    /// <summary>System waits 10 seconds, and then sends the old values. The service never works on both at the same time.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServiceThatNeedsTooLong_GetsTheNextValuesAfterItsEnd(bool isOwnChange)
    {
        await using Lamp lamp = await Lamp.StartAsync();
        LampService service = lamp.Service;
        TaskCompletionSource entered = new(), release = new();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnUse = async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            entered.TrySetResult();
            await release.Task;
        };

        using var gaveUp = new CancellationTokenSource();
        Task first = isOwnChange ? service.Context.ChangeSettingsAsync<LampSettings>(new(SettingEdit.Set("color", "blue")), service.UseSettingsAsync) : UseAsync("blue", gaveUp.Token);
        await entered.Task.WaitAsync(s_timeout);
        await gaveUp.CancelAsync();
        if (!isOwnChange)
        {
            await Assert.ThrowsAsync<Exception>(() => first);
            await cancelled.Task.WaitAsync(s_timeout);
        }
        Task<string?> second = UseAsync("red", CancellationToken.None);
        await lamp.Machine.Process.PingAsync(CancellationToken.None);
        Assert.AreEqual("red blue", string.Join(' ', service.Colors));
        service.OnUse = null;
        release.SetResult();
        Assert.IsNull(await second.WaitAsync(s_timeout));
        if (isOwnChange) await first.WaitAsync(s_timeout);
        Assert.AreEqual("red blue red", string.Join(' ', service.Colors));
        Assert.AreEqual("red", service.Context.GetSettings<LampSettings>().Color);

        Task<string?> UseAsync(string color, CancellationToken cancellationToken) => lamp.Machine.Process.UseSettingsAsync("sample.lamp", $$$"""{"color":"{{{color}}}","password":{"$secret":true}}""", cancellationToken);
    }

    [TestMethod]
    public async Task OnlyAServiceThatIsReady_UsesOtherValues()
    {
        await using Lamp lamp = await Lamp.StartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => lamp.Machine.Process.UseSettingsAsync("sample.none", "{}", default));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, exception.Code);
        Assert.AreEqual("The service cannot use other settings of 'sample.lamp.switch' while it runs. Its class does not implement IUseSettings<LampSwitch>.", await lamp.Machine.Process.UseSettingsAsync("sample.lamp.switch", "{}", default));

        // The stop waits for what the service does, which learns that it has to end.
        TaskCompletionSource entered = new();
        lamp.Service.OnUse = async (_, cancellationToken) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        Task<string?> use = lamp.Machine.Process.UseSettingsAsync("sample.lamp", "{}", default);
        await entered.Task.WaitAsync(s_timeout);
        await lamp.Machine.StopAsync();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => use);
    }

    /// <summary>A machine with the lamp.</summary>
    private sealed class Lamp : IAsyncDisposable
    {
        private readonly List<LampService> _services = [];

        internal TestMachine Machine { get; private set; } = null!;

        internal LampService Service => _services[^1];

        internal static async Task<Lamp> StartAsync(TimeProvider? time = null, Action<string>? output = null)
        {
            var lamp = new Lamp();
            lamp.Machine = await TestMachine.StartAsync<LampService>(new TestMachineOptions { Settings = [s_before], Time = time, Output = output }, context =>
            {
                var service = new LampService(context.GetSettings<LampSettings>(), context.GetSettings<LampSwitch>(), context);
                lamp._services.Add(service);
                return service;
            });
            return lamp;
        }

        public ValueTask DisposeAsync() => Machine.DisposeAsync();
    }
}

/// <summary>How the lamp shines.</summary>
[MelodySettings("sample.lamp", SettingRisk.None, IsLive = true, Json = typeof(LiveSettingsTestsJson))]
internal sealed record LampSettings : ICheckSettings
{
    /// <summary>The color.</summary>
    [System.ComponentModel.DataAnnotations.StringLength(10)]
    public string Color { get; init; } = "white";

    /// <summary>Whose lamp it is.</summary>
    public string Account { get; init; } = "owner";

    /// <summary>What opens the lamp.</summary>
    [BelongsTo(nameof(Account))]
    public Secret? Password { get; init; }

    public void Check(SettingProblems problems)
    {
        if (Color == "none") problems.Add("This is no color.", "color");
    }
}

/// <summary>Whether the lamp shines at all. It needs a new start.</summary>
[MelodySettings("sample.lamp.switch", SettingRisk.None, Json = typeof(LiveSettingsTestsJson))]
internal sealed record LampSwitch
{
    /// <summary>Whether it is on.</summary>
    public bool IsOn { get; init; } = true;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LampSettings))]
[JsonSerializable(typeof(LampSwitch))]
internal sealed partial class LiveSettingsTestsJson : JsonSerializerContext;

/// <summary>A service with a live group and another one.</summary>
[MelodyService("sample.lamp")]
internal sealed class LampService : IUseSettings<LampSettings>
{
    public LampService(LampSettings settings, LampSwitch isOn, ServiceContext context)
    {
        _ = isOn;
        Context = context;
        Colors.Add(settings.Color);
    }

    internal ServiceContext Context { get; }

    /// <summary>Gets each color since the start.</summary>
    internal List<string> Colors { get; } = [];

    internal string? Password { get; private set; }

    internal bool WasOnLoop { get; private set; }

    /// <summary>Gets or sets what the service has to do for other values.</summary>
    internal Func<LampSettings, CancellationToken, Task>? OnUse { get; set; }

    public async Task UseSettingsAsync(LampSettings settings, CancellationToken cancellationToken)
    {
        WasOnLoop = Context.Loop.IsCurrent;
        Colors.Add(settings.Color);
        Password = settings.Password?.Reveal();
        if (OnUse is { } use) await use(settings, cancellationToken);
    }
}
