// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;
using static XenoAtom.Melody.System.Tests.TestSettings;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Whom System believes to be the caller of <c>melody.settings</c>.</summary>
[TestClass]
public sealed class SettingsCallerTests
{
    private readonly string _folder = Directory.CreateTempSubdirectory("melody-settings-caller-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Zone(string zone) => new("zone", SettingEditKind.Set, $"\"{zone}\"");

    [TestMethod]
    public async Task ChangeOfAPc_BelongsToItsKey()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings desk = machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>();
        string id = await BeginAsync(desk, Zone("Paris"));
        Assert.AreEqual(("melody.devlink", "desk"), ((await ReadAsync(desk)).Trial!.By, (await ReadAsync(desk)).Trial!.For));
        await UntilAsync(desk, id, "watching");
        await machine.Harness.AdvanceAsync(3);

        // Another PC comes over the same service, with the same rights, and even with the same name.
        ISettings laptop = machine.ConnectPc(Pc('b', "desk")).GetClient<ISettings>();
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => laptop.ConfirmAsync(id));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(laptop, id));

        // The new connection that proves that the PC still reaches the machine. Its name can have changed.
        ISettings again = machine.ConnectPc(Pc('a', "desk 2")).GetClient<ISettings>();
        await again.ConfirmAsync(id).WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(again, id)).Result);
        SettingsRevision revision = await FirstAsync(laptop.GetHistoryAsync(Clock));
        Assert.AreEqual(("melody.devlink", "desk"), (revision.By, revision.For));
        Assert.DoesNotContain(new string('a', 64), File.ReadAllText(Path.Combine(machine.Root, Clock, "main.json")), "The key says nothing to a person.");
    }

    [TestMethod]
    public async Task AGrantLostWhileCheckingACall_PreventsTheChange()
    {
        await using SettingsMachine machine = new(_folder);
        await machine.StartAsync();
        ISettings editor = machine.OpenEditor();
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task changing = editor.ChangeAsync(new(id, Clock, (await ReadAsync(editor)).View, [Zone("Paris")]));
        await UntilAsync(editor, id, "checking");
        await machine.GrantAsync("sample.editor", "read");
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => changing);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>All PCs would be the same caller otherwise.</summary>
    [TestMethod]
    [DataRow(null, null)]
    [DataRow("", "desk")]
    [DataRow("no key", "desk")]
    [DataRow("a", "")]
    [DataRow("a", "two\nlines")]
    [DataRow("a", "01234567890123456789012345678901234567890123456789012345678901234")]
    public async Task ServiceOfThePcs_HasToSayWhichOneItIs(string? key, string? name)
    {
        await using SettingsMachine machine = new(_folder);
        JsonRpcConnection connection = machine.ConnectPc(name is null ? null : new RelayedPc(key == "a" ? new string('a', 64) : key!, name));
        JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => connection.Completion.WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, refusal.Code);
        Assert.Contains("which one", refusal.Message);
    }

    /// <summary>Each other service only speaks for itself, also one that calls itself as the service of the PCs and does not have all contracts.</summary>
    [TestMethod]
    [DataRow("sample.editor")]
    [DataRow("melody.devlink")]
    public async Task WhatAnotherServiceSaysAboutAPc_DoesNotCount(string service)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        await machine.StartAsync();
        ISettings desk = machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>();
        string id = await BeginAsync(desk, Zone("Paris"));
        await UntilAsync(desk, id, "watching");
        await machine.Harness.AdvanceAsync(3);

        ISettings other = machine.Connect(new BrokerClient(service, 900, [new ContractRight("melody.settings", 1, ["read", "change"])]), Pc('a', "desk")).GetClient<ISettings>();
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => other.ConfirmAsync(id));
        await machine.Harness.AdvanceAsync(57);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(desk, id)).Result);

        string own = await BeginAsync(other, Zone("Oslo"));
        SettingsTrial trial = (await ReadAsync(other)).Trial!;
        Assert.AreEqual((service, (string?)null), (trial.By, trial.For));
        await UntilAsync(other, own, "watching");
        await machine.Harness.AdvanceAsync(60);
        await machine.EndAsync(other, own);
    }

    private static async Task<SettingsRevision> FirstAsync(IAsyncEnumerable<SettingsRevision> revisions)
    {
        await foreach (SettingsRevision revision in revisions.WithTimeout()) return revision;
        throw new InvalidOperationException("There is no version.");
    }
}
