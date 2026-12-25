// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A service that changes its own settings, from its own point of view.</summary>
[TestClass]
public sealed class ServiceSettingsChangeTests
{
    /// <summary>A text that nothing has by chance.</summary>
    private const string Text = "hunter2-Zq8\"\\ж🔑";

    private static readonly LoginSettings s_settings = new() { Account = "me", Password = new Secret(Text), Networks = new() { ["home"] = new LoginNetwork { Name = "home", Password = new Secret("12345678") } } };

    [TestMethod]
    public async Task Service_UsesTheNewValuesWithoutANewStart()
    {
        await using var test = await Login.StartAsync();
        ServiceContext context = test.Context;
        Task savedBefore = context.SettingsSaved;
        Assert.IsTrue(savedBefore.IsCompletedSuccessfully);

        LoginSettings? used = null;
        bool isOnLoop = false;
        SettingProblem[] problems = await context.ChangeSettingsAsync<LoginSettings>(new(SettingEdit.Set("networks/guest", new JsonObject { ["network-name"] = "guest" })), (settings, cancellationToken) =>
        {
            Assert.AreEqual(context.Stopping, cancellationToken);
            (used, isOnLoop) = (settings, context.Loop.IsCurrent);
            return Task.CompletedTask;
        });
        Assert.IsEmpty(problems);
        Assert.IsTrue(isOnLoop);

        // The passwords have not changed, so the service has them again without asking System for their text.
        CollectionAssert.AreEquivalent(new[] { "guest", "home" }, used!.Networks.Keys);
        Assert.AreEqual((Text, "12345678"), (used.Password!.Reveal(), used.Networks["home"].Password!.Reveal()));
        LoginSettings now = context.GetSettings<LoginSettings>();
        Assert.AreEqual((2, Text), (now.Networks.Count, now.Password!.Reveal()));

        Task saved = context.SettingsSaved;
        Assert.IsFalse(saved.IsCompleted);
        await test.Machine.SaveSettingsAsync();
        await saved.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.HasCount(1, test.Contexts);

        await test.Machine.RestartAsync();
        now = test.Context.GetSettings<LoginSettings>();
        Assert.AreEqual((2, Text, "12345678"), (now.Networks.Count, now.Password!.Reveal(), now.Networks["home"].Password!.Reveal()));
    }

    [TestMethod]
    public async Task ChangeThatIsNotSaved_GoesBackWithTheNextProcess()
    {
        await using var test = await Login.StartAsync();
        Assert.IsEmpty(await test.AddGuestAsync());
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(test.AddGuestAsync);
        Assert.AreEqual((JsonRpcErrorCodes.WrongState, "The change before this one is not saved yet. A test saves it with SaveSettingsAsync."), (exception.Code, exception.Message));

        await test.Machine.RestartAsync();
        Assert.HasCount(1, test.Context.GetSettings<LoginSettings>().Networks);
        Assert.IsTrue(test.Context.SettingsSaved.IsCompletedSuccessfully);
        Assert.IsEmpty(await test.AddGuestAsync());
    }

    [TestMethod]
    public async Task ChangeThatTheMachineRefuses_ChangesNothing()
    {
        await using var test = await Login.StartAsync();
        Task saved = test.Context.SettingsSaved;

        await AssertAsync("networks/home/security", "This must be one of: Copy, Direct.", SettingEdit.Set("networks/home/security", "Cable"));
        await AssertAsync("password", "This is a password. Its text cannot be here: only the method for passwords accepts it, for example with 'melody settings set'.", SettingEdit.Set("password", "another-52d8"));
        await AssertAsync("password", "Only System uses the numbers of passwords. { \"$secret\": true } says that the present password stays.", SettingEdit.Set("password", new JsonObject { ["$secret"] = 1 }));
        await AssertAsync("password", "This password was set for another 'account' than now. Set it again together with 'account', or set it to null if there is none.", SettingEdit.Set("account", "you"));
        await AssertAsync("networks/home/password", "This password was set for another 'network-name' and 'security' than now. Set it again together with 'network-name' and 'security', or set it to null if there is none.",
            SettingEdit.Set("networks/home/security", "Direct"));
        Assert.AreSame(saved, test.Context.SettingsSaved);
        Assert.AreEqual("me", test.Context.GetSettings<LoginSettings>().Account);

        // The same values again need nothing of the service.
        Assert.IsEmpty(await test.Context.ChangeSettingsAsync<LoginSettings>(new(SettingEdit.Set("account", "me")), static (_, _) => throw new AssertFailedException()));
        Assert.AreSame(saved, test.Context.SettingsSaved);

        Assert.Contains("does not get the settings ProbeCards", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => test.Context.ChangeSettingsAsync<ProbeCards>(new(), static (_, _) => Task.CompletedTask))).Message);

        async Task AssertAsync(string path, string text, params SettingEdit[] edits)
        {
            SettingProblem problem = Assert.ContainsSingle(await test.Context.ChangeSettingsAsync<LoginSettings>(new(edits), static (_, _) => throw new AssertFailedException()));
            Assert.AreEqual(new SettingProblem(path, text), problem);
        }
    }

    [TestMethod]
    public async Task ChangeThatTheServiceItselfRefuses_ChangesNothing()
    {
        ServiceContext? context = null;
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>(new TestMachineOptions(), created =>
        {
            context = created;
            return new ProbeService(created.GetSettings<ProbeCards>(), created.GetSettings<ProbeSettings>());
        });
        JsonNode servers = new JsonArray("10.0.0.1", "10.0.0.1");
        SettingProblem[] problems = await context!.ChangeSettingsAsync<ProbeCards>(new(SettingEdit.Set("nameServers", servers)), static (_, _) => throw new AssertFailedException());
        CollectionAssert.AreEqual(new[] { new SettingProblem("nameServers", "One server is there twice.") }, problems);
        Assert.IsTrue(context.SettingsSaved.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task ServiceThatCannotUseTheValues_SaysWhyAndGetsTheException()
    {
        await using var test = await Login.StartAsync();
        FormatException exception = await Assert.ThrowsExactlyAsync<FormatException>(() => test.Context.ChangeSettingsAsync<LoginSettings>(new(new SettingEdit("networks/home", SettingEditKind.Remove)), static (_, _) => throw new FormatException("The card is gone.")));
        Assert.AreEqual("The card is gone.", exception.Message);

        // A machine starts the service again now.
        await test.Machine.RestartAsync();
        Assert.HasCount(1, test.Context.GetSettings<LoginSettings>().Networks);
    }

    /// <summary>The test would test something that no machine does.</summary>
    [TestMethod]
    public async Task ChangeThatTheServiceDoesNotUseYet_CannotBeSaved()
    {
        await using var test = await Login.StartAsync();
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        Task<SettingProblem[]> change = test.Context.ChangeSettingsAsync<LoginSettings>(new(new SettingEdit("networks/home", SettingEditKind.Remove)), (settings, _) =>
        {
            Assert.IsEmpty(settings.Networks);
            entered.SetResult();
            return release.Task;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(test.Machine.SaveSettingsAsync);
        Assert.AreEqual("The service 'sample.login' does not use the settings that it has asked for, so a machine would not save them.", exception.Message);

        release.SetResult();
        Assert.IsEmpty(await change.WaitAsync(TimeSpan.FromSeconds(10)));
        await test.Machine.SaveSettingsAsync();
    }

    /// <summary>The service <c>sample.login</c> on a test machine, with the context of each process.</summary>
    private sealed class Login : IAsyncDisposable
    {
        internal TestMachine Machine { get; private set; } = null!;

        internal List<ServiceContext> Contexts { get; } = [];

        internal ServiceContext Context => Contexts[^1];

        internal static async Task<Login> StartAsync()
        {
            var login = new Login();
            login.Machine = await TestMachine.StartAsync<LoginService>(new TestMachineOptions { Settings = [s_settings] }, context =>
            {
                login.Contexts.Add(context);
                return new LoginService(context.GetSettings<LoginSettings>());
            });
            return login;
        }

        internal Task<SettingProblem[]> AddGuestAsync() =>
            Context.ChangeSettingsAsync<LoginSettings>(new(SettingEdit.Set("networks/guest", new JsonObject { ["network-name"] = "guest" })), static (_, _) => Task.CompletedTask);

        public ValueTask DisposeAsync() => Machine.DisposeAsync();
    }
}
