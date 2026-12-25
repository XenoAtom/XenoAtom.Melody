// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A change of settings, as the PC makes it: who confirms it, over which connection, and what a lost connection does.</summary>
[TestClass]
public sealed class SettingsTests
{
    private const string OldAddress = "10.0.2.15", NewAddress = "10.0.2.50";

    private static readonly SettingEdit[] s_edits = [new("nameServers", SettingEditKind.Set, """["10.0.2.3"]""")];

    private static readonly SettingEdit[] s_newAddress = [new("cards/52:54:00:12:34:56/address", SettingEditKind.Set, $"\"{NewAddress}/24\"")];

    private readonly FakeSettings _settings = new();

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task AllGroups_AreOnOnePage()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        Assert.AreSequenceEqual([FakeSettings.Display, FakeSettings.Network, FakeSettings.Time], (await machine.Device.ListSettingsGroupsAsync()).Select(static group => group.Name));
        Assert.AreEqual("1-1", (await machine.Device.GetSettingsAsync(FakeSettings.Time)).View);
    }

    /// <summary>A machine with an older image has only the old way to change a setting, which has no way back. The library does not use it.</summary>
    [TestMethod]
    public async Task AnOlderMachine_HasNoSettings()
    {
        var services = new EarlierServices();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: services);
        foreach (Func<Task> call in (Func<Task>[])
        [
            () => machine.Device.ListSettingsGroupsAsync(),
            () => machine.Device.GetSettingsAsync(FakeSettings.Network),
            () => machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits),
            () => machine.Device.ProposeSettingsAsync(FakeSettings.Network, "1-1", s_edits, null),
        ])
        {
            Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(call)).Code);
        }
        Assert.IsFalse(await machine.Device.HasContractAsync("melody.settings"));
        Assert.IsTrue(await machine.Device.HasContractAsync("melody.services"));
        Assert.AreEqual(0, services.Changes);
    }

    [TestMethod]
    public async Task AChangeThatCanCutTheConnection_IsConfirmedOverANewOne()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        var steps = new List<string>();
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits, new SettingsChangeOptions { Reason = "A test", OnStep = state => steps.Add(state.Step) });
        Assert.AreEqual((SettingsResult.Saved, 13), (outcome.Change?.Result, outcome.Change?.Revision));
        Assert.AreEqual((13, "127.0.0.1", null), (outcome.State?.Revision, outcome.ConfirmedAt, outcome.NotReached));
        Assert.AreSequenceEqual(["checking", "starting", "confirming", "saved"], steps);

        SettingsRequest request = _settings.Requests.Single();
        Assert.AreEqual((FakeSettings.Network, "1-1", "A test", outcome.Id), (request.Group, request.View, request.Reason, request.Id));
        Assert.AreEqual(s_edits.Single(), request.Edits.Single());
        Assert.MatchesRegex("^[0-9a-f]{32}$", outcome.Id);
        (string id, JsonRpcConnection connection) = _settings.Confirmed.Single();
        Assert.AreEqual(outcome.Id, id);
        CollectionAssert.DoesNotContain(_settings.Watching, connection);
        Assert.IsFalse((await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 1)).IsGranted, "The machine is claimed.");
    }

    [TestMethod]
    public async Task AChangeWithoutARisk_NeedsNoConfirmation()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome outcome = await machine.Device.UndoSettingsAsync(FakeSettings.Time, "1-1", 11);
        Assert.AreEqual((SettingsResult.Saved, null), (outcome.Change?.Result, outcome.ConfirmedAt));
        Assert.AreEqual("11", _settings.Requests.Single().Edits.Single().Path);
        Assert.IsEmpty(_settings.Confirmed);
    }

    [TestMethod]
    public async Task ARefusedChange_TellsWhy()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        _settings.Answer = static _ => Task.FromResult<SettingProblem[]>([new("nameServers", "It is not an address.")]);
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual((null, false, "nameServers"), (outcome.Change, outcome.IsUnknown, outcome.Problems.Single().Path));
        Assert.IsEmpty(_settings.Watching);

        _settings.Answer = static _ => throw new JsonRpcException(SettingsErrorCodes.Busy, "A deployment runs.");
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits));
        Assert.AreEqual(SettingsErrorCodes.Busy, exception.Code);
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.ChangeSettingsAsync("test.none", "1-1", s_edits));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, exception.Code);

        await machine.Device.ReleaseAsync();
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 10);
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits));
        Assert.HasCount(2, _settings.Requests);
    }

    [TestMethod]
    public async Task ALostAnswer_SendsTheSameRequestAgain()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        LoseFirstAnswer(machine);
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.HasCount(2, _settings.Requests);
        Assert.AreEqual(outcome.Id, _settings.Requests[0].Id);
        Assert.AreEqual(outcome.Id, _settings.Requests[1].Id);
    }

    [TestMethod]
    public async Task APassword_GoesOnlyIntoTheMethodForPasswords()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [_settings, new FakeDeploy()]);
        LoseFirstAnswer(machine);
        SettingPassword password = new("password", "secret-7c1e");
        SettingsOutcome outcome = await machine.Device.SetPasswordsAsync(FakeSettings.Network, "1-1", s_edits, [password], new SettingsChangeOptions { Reason = "A test" });
        Assert.AreEqual((SettingsResult.Saved, "127.0.0.1"), (outcome.Change?.Result, outcome.ConfirmedAt));

        // The answer to the first request was lost.
        Assert.AreSequenceEqual([password, password], _settings.Passwords);
        Assert.HasCount(2, _settings.Requests);
        foreach (SettingsRequest request in _settings.Requests)
        {
            Assert.AreEqual((FakeSettings.Network, "1-1", "A test", outcome.Id), (request.Group, request.View, request.Reason, request.Id));
            Assert.AreEqual(s_edits.Single(), request.Edits.Single());
        }
        Assert.DoesNotContain("7c1e", $"{outcome} {password}");
    }

    [TestMethod]
    public async Task APasswordNeedsANewDiagnosticsCheckAfterALostAnswer()
    {
        (Socket service, Socket other) = await PairedMachine.CreateSocketPairAsync();
        using Socket end = service;
        var deploy = new FakeDeploy();
        deploy.OpenTunnel = (_, _) => deploy.Tunnels.Count == 1
            ? throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, "It has none.")
            : Task.FromResult(PairedMachine.CreateDescriptor(other));
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [_settings, deploy]);
        LoseFirstAnswer(machine);
        SettingsOutcome outcome = await machine.Device.SetPasswordsAsync(FakeSettings.Network, "1-1", s_edits, [new SettingPassword("password", "test-value")]);
        Assert.HasCount(2, deploy.Tunnels);
        Assert.HasCount(1, _settings.Requests);
        Assert.IsTrue(outcome.IsUnknown, "The first request may have been accepted.");
    }

    /// <summary>The text would be in the memory of the service that ends the encryption.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task APassword_IsNotSentWhenOthersCanReadIt(bool hasAnswer)
    {
        (Socket service, Socket other) = await PairedMachine.CreateSocketPairAsync();
        using Socket end = service;
        var deploy = new FakeDeploy { OpenTunnel = (_, _) => hasAnswer ? Task.FromResult(PairedMachine.CreateDescriptor(other)) : throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "It has just started.") };
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [_settings, deploy]);
        Exception exception = await Assert.ThrowsAsync<Exception>(() => machine.Device.SetPasswordsAsync(FakeSettings.Network, "1-1", s_edits, [new SettingPassword("password", "secret-7c1e")]));
        Assert.Contains(hasAnswer ? "Nothing was sent. The diagnostics of melody.devlink are open" : "It has just started.", exception.Message);
        Assert.AreEqual(new TunnelRequest(TunnelKind.Diagnostics, "melody.devlink"), deploy.Tunnels.Single());
        Assert.IsEmpty(_settings.Requests);
        Assert.IsEmpty(_settings.Passwords);
    }

    [TestMethod]
    public async Task AChangeThatTheMachineHasForgotten_IsNotRepeated()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);

        // The answer is lost, and System has started again before the second request.
        LoseFirstAnswer(machine, static () => throw new JsonRpcException(SettingsErrorCodes.OldRevision, "The settings have changed."));
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual((true, null, 12), (outcome.IsUnknown, outcome.Change, outcome.State?.Revision));
        Assert.HasCount(2, _settings.Requests);

        // It starts again while the PC follows the change.
        _settings.Answer = static _ => Task.FromResult<SettingProblem[]>([]);
        _settings.OnWatch = static _ => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "System does not know this change.");
        outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual((true, null, 12), (outcome.IsUnknown, outcome.Change, outcome.State?.Revision));
        Assert.HasCount(3, _settings.Requests);
        Assert.IsEmpty(_settings.Confirmed);
    }

    [TestMethod]
    public async Task AQuestion_IsAllowed_AndTheOneWhoAllowsItConfirms()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome asked = await machine.Device.ProposeSettingsAsync(FakeSettings.Network, "1-1", s_edits, "For the test");
        Assert.AreEqual((SettingsResult.Running, "asking", 7), (asked.Change?.Result, asked.Change?.Step, asked.Change?.Proposal));
        Assert.AreEqual((asked.Id, "For the test"), (_settings.Requests.Single().Id, _settings.Requests.Single().Reason));
        Assert.IsTrue((await machine.Device.Open<IDevlink>().ClaimAsync("another PC", 1)).IsGranted, "The other PC needs the machine for its answer.");
        await machine.Device.Open<IDevlink>().ReleaseAsync("another PC");

        var steps = new List<string>();
        Task<SettingsOutcome> followed = machine.Device.FollowSettingsAsync(FakeSettings.Network, asked.Id, state => steps.Add(state.Step));
        SettingsQuestion question = await machine.Device.GetSettingsProposalAsync((await machine.Device.ListSettingsProposalsAsync()).Single().Number);
        Assert.AreEqual((7, "nameServers"), (question.Proposal.Number, question.Changes.Single().Path));
        while (_settings.Watching.Count < 2) await Task.Delay(10);
        SettingsOutcome allowed = await machine.Device.AllowSettingsAsync(question);
        Assert.AreEqual((SettingsResult.Saved, "127.0.0.1"), (allowed.Change?.Result, allowed.ConfirmedAt));
        Assert.AreEqual(allowed.Id, _settings.Confirmed.Single().Id);
        Assert.AreNotEqual(asked.Id, allowed.Id);

        SettingsOutcome end = await followed;
        Assert.AreEqual((SettingsResult.Saved, 13, null), (end.Change?.Result, end.State?.Revision, end.ConfirmedAt));
        Assert.AreEqual("asking", steps[0]);
        Assert.AreEqual("saved", steps[^1]);
    }

    [TestMethod]
    public async Task ARefusedQuestion_ChangesNothing()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome asked = await machine.Device.ProposeUndoSettingsAsync(FakeSettings.Network, "1-1", 11);
        SettingsQuestion question = await machine.Device.GetSettingsProposalAsync(7);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.RefuseSettingsAsync(question with { View = "0-1" }))).Code);
        await machine.Device.RefuseSettingsAsync(question);
        SettingsOutcome end = await machine.Device.FollowSettingsAsync(FakeSettings.Network, asked.Id);
        Assert.AreEqual((SettingsResult.Refused, false), (end.Change?.Result, end.IsUnknown));
        Assert.IsEmpty(await machine.Device.ListSettingsProposalsAsync());
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.AllowSettingsAsync(question))).Code);

        _settings.Answer = static _ => Task.FromResult<SettingProblem[]>([new(string.Empty, "This changes nothing.")]);
        end = await machine.Device.ProposeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual(("This changes nothing.", null), (end.Problems.Single().Text, end.Change));
    }

    [TestMethod]
    public async Task AQuestion_SurvivesItsConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        LoseFirstAnswer(machine);
        SettingsOutcome asked = await machine.Device.ProposeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual("asking", asked.Change?.Step);
        Assert.AreSequenceEqual([asked.Id, asked.Id], _settings.Requests.Select(static request => request.Id));

        Task<SettingsOutcome> followed = machine.Device.FollowSettingsAsync(FakeSettings.Network, asked.Id);
        while (_settings.Watching.Count < 2) await Task.Delay(10);
        await machine.RestartAsync();
        while (_settings.Watching.Count < 3) await Task.Delay(10);
        await machine.Device.RefuseSettingsAsync(await machine.Device.GetSettingsProposalAsync(7));
        Assert.AreEqual(SettingsResult.Refused, (await followed).Change?.Result);
    }

    [TestMethod]
    public async Task AChange_SurvivesItsConnection()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        _settings.OnTry = machine.RestartAsync; // As a change of melody.devlink does.
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.HasCount(1, _settings.Requests);
        Assert.HasCount(1, _settings.Confirmed);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ANewAddress_ConfirmsTheChange_AndStays()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using Cable old = new(machine.Known.Port), @new = new(machine.Known.Port) { IsSilent = true };
        await using MelodyDevice device = CreateDevice(machine, old, @new);
        _settings.OnTry = () =>
        {
            (old.IsSilent, @new.IsSilent) = (true, false);
            return Task.CompletedTask;
        };
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress);
        Assert.AreEqual((SettingsResult.Saved, 13), (outcome.Change?.Result, outcome.State?.Revision));
        Assert.HasCount(1, _settings.Confirmed);
        Assert.AreEqual(@new.Port, device.Device.Port);
        await device.Open<IDevlink>().GetDeviceAsync();
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(false, "does not reach test-vm at 127.0.0.1")]
    [DataRow(true, "is not test-vm")]
    public async Task AnAnswerOfTheOldAddress_DoesNotConfirmANewOne(bool isOther, string reason)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using Cable old = new(machine.Known.Port), @new = new(machine.Known.Port) { IsSilent = !isOther };
        await using MelodyDevice device = CreateDevice(machine, old, @new, isOther ? new string('0', machine.Known.MachineKey.Length) : null);
        Task<SettingsOutcome> change = device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress, new SettingsChangeOptions { OnStep = state => { if (state.NeedsConfirmation) _ = ExpireAsync(); } });
        SettingsOutcome outcome = await change;
        Assert.AreEqual((SettingsResult.Undone, null), (outcome.Change?.Result, outcome.ConfirmedAt));
        Assert.Contains(reason, outcome.NotReached!);
        Assert.IsEmpty(_settings.Confirmed);
        Assert.AreEqual(old.Port, device.Device.Port);

        async Task ExpireAsync()
        {
            // Only a whole connection shows that another computer has the new address, however long it takes. That nobody answers there is known from the first attempt on.
            if (isOther) await @new.WaitUntilGivenUpAsync(TestContext.CancellationToken);
            else await Task.Delay(1500, TestContext.CancellationToken);
            _settings.Expire();
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASilentConnection_IsReplaced()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using var cable = new Cable(machine.Known.Port);
        await using var device = new MelodyDevice(machine.Known with { Port = cable.Port }, machine.Key);
        long start = 0;
        TimeSpan? silence = null;
        _settings.OnTry = () =>
        {
            cable.ResetMachine(); // Both sides keep their old connections, and hear nothing.
            start = TimeProvider.System.GetTimestamp();
            return Task.CompletedTask;
        };
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits, new SettingsChangeOptions
        {
            // Only a new connection can tell this.
            OnStep = state => { if (state.NeedsConfirmation) silence ??= TimeProvider.System.GetElapsedTime(start); },
        });
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.IsNotNull(silence);
        Assert.IsLessThan(TimeSpan.FromSeconds(15), silence.Value); // Without this, a WebSocket needs 20 seconds.
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AChangeOfTheScreen_AsksThePerson(bool isSeen)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        int asked = 0;
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Display, "1-1", s_edits, new SettingsChangeOptions
        {
            AskPerson = (state, _) =>
            {
                asked++;
                Assert.IsTrue(state.NeedsConfirmation);
                if (!isSeen) _settings.Expire();
                return Task.FromResult(isSeen);
            },
        });
        Assert.AreEqual((isSeen ? SettingsResult.Saved : SettingsResult.Undone, 1, isSeen ? 1 : 0), (outcome.Change?.Result, asked, _settings.Confirmed.Count));
        Assert.IsNull(outcome.NotReached);
    }

    [TestMethod]
    public async Task ThePersonIsNotAsked_AfterTheEnd()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Display, "1-1", s_edits, new SettingsChangeOptions
        {
            AskPerson = async (_, cancellationToken) =>
            {
                _settings.Expire();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return true;
            },
        });
        Assert.AreEqual(SettingsResult.Undone, outcome.Change?.Result);
        Assert.IsEmpty(_settings.Confirmed);
    }

    [TestMethod]
    public async Task AQuestionThatFails_ConfirmsNothing()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await Assert.ThrowsExactlyAsync<IOException>(() => machine.Device.ChangeSettingsAsync(FakeSettings.Display, "1-1", s_edits, new SettingsChangeOptions
        {
            AskPerson = (_, _) =>
            {
                _settings.Expire();
                throw new IOException("There is no terminal.");
            },
        }));
        Assert.IsEmpty(_settings.Confirmed);
    }

    [TestMethod]
    public async Task WithoutAPersonToAsk_TheChangeWaits()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Display, "1-1", s_edits);
        Assert.AreEqual((SettingsResult.Running, true, 60), (outcome.Change?.Result, outcome.Change?.NeedsConfirmation, outcome.Change?.SecondsLeft));
        Assert.IsEmpty(_settings.Confirmed);

        outcome = await machine.Device.ConfirmSettingsAsync(FakeSettings.Display, outcome.Id);
        Assert.AreEqual((SettingsResult.Saved, 13), (outcome.Change?.Result, outcome.State?.Revision));
        Assert.HasCount(1, _settings.Confirmed);
    }

    [TestMethod]
    public async Task ASecondCardWithAnExistingAddress_StillNeedsANewConnectionThere()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using Cable old = new(machine.Known.Port), @new = new(machine.Known.Port);
        await using MelodyDevice device = CreateDevice(machine, old, @new);
        SettingValue tried = _settings.Values.Tried.Single();
        _settings.Values = ([tried with { Path = "cards/52:54:00:12:34:57/address" }], [tried]);
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.AreEqual(@new.Port, device.Device.Port);
    }

    [TestMethod]
    public async Task AnAddressWithoutAWayToReachIt_IsNotConfirmedAtTheOldOne()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { FindAt = static _ => null });
        _settings.Values = ([], [new(s_newAddress[0].Path, s_newAddress[0].Value!, "machine")]);
        _settings.OnTry = () =>
        {
            _ = Task.Delay(500, TestContext.CancellationToken).ContinueWith(_ => _settings.Expire(), TaskScheduler.Default);
            return Task.CompletedTask;
        };
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress);
        Assert.IsEmpty(_settings.Confirmed);
        Assert.AreEqual(SettingsResult.Undone, outcome.Change?.Result);
        Assert.Contains(NewAddress, outcome.NotReached!);
    }

    /// <summary>The port of a virtual machine leads to the address that QEMU gives, and to no other one.</summary>
    [TestMethod]
    [Timeout(60_000)]
    [DataRow(OldAddress, SettingsResult.Saved)]
    [DataRow(NewAddress, SettingsResult.Undone)]
    public async Task AVirtualMachine_CanOnlyHaveTheFixedAddressOfItsPort(string address, string result)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        using var process = Process.GetCurrentProcess();
        await using var device = new MelodyDevice(machine.Known with { Vm = VirtualMachine.Create(process, machine.Folder) }, machine.Key, new MelodyDeviceOptions());
        SettingEdit edit = s_newAddress[0] with { Value = $"\"{address}/24\"" };
        _settings.Values = ([], [new(edit.Path, edit.Value, "machine")]);
        if (result == SettingsResult.Undone)
        {
            _settings.OnTry = () =>
            {
                _ = Task.Delay(500, TestContext.CancellationToken).ContinueWith(_ => _settings.Expire(), TaskScheduler.Default);
                return Task.CompletedTask;
            };
        }
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", [edit], cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(result, outcome.Change?.Result);
        Assert.HasCount(result == SettingsResult.Saved ? 1 : 0, _settings.Confirmed);
    }

    [TestMethod]
    public async Task ALostAllowReply_JoinsTheSameAnswer()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        SettingsOutcome asked = await machine.Device.ProposeSettingsAsync(FakeSettings.Network, "1-1", s_edits);
        SettingsQuestion question = await machine.Device.GetSettingsProposalAsync(7);
        LoseFirstAnswer(machine);
        SettingsOutcome outcome = await machine.Device.AllowSettingsAsync(question, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.AreSequenceEqual([asked.Id, outcome.Id, outcome.Id], _settings.Requests.Select(static request => request.Id));
        Assert.AreEqual(outcome.Id, _settings.Confirmed.Single().Id);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheNewAddressStaysWhenTheOldOneReportsSavedFirst()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using Cable old = new(machine.Known.Port), @new = new(machine.Known.Port);
        await using MelodyDevice device = CreateDevice(machine, old, @new);
        _settings.OnConfirm = static () => Task.Delay(Timeout.Infinite);
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.AreEqual(@new.Port, device.Device.Port);
        Assert.HasCount(1, _settings.Confirmed);
    }

    [TestMethod]
    public async Task AStateThatCannotShowItsValues_DoesNotProveTheAddress()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        _settings.More = _settings.More with { Problems = [new("", "The values are too large to show.")] };
        _settings.OnTry = () =>
        {
            _ = Task.Delay(500, TestContext.CancellationToken).ContinueWith(_ => _settings.Expire(), TaskScheduler.Default);
            return Task.CompletedTask;
        };
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_newAddress);
        Assert.IsEmpty(_settings.Confirmed);
        Assert.AreEqual(SettingsResult.Undone, outcome.Change?.Result);
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ASilentStateRead_HasADeadline()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(2) });
        int reads = 0;
        _settings.OnRead = () =>
        {
            Interlocked.Increment(ref reads);
            return Task.Delay(Timeout.Infinite);
        };

        // The deadline includes the connection. On a slow computer, it can end the call before the machine gets it, which proves nothing about the read.
        while (Volatile.Read(ref reads) == 0)
        {
            JsonRpcException timeout = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.GetSettingsAsync(FakeSettings.Network, TestContext.CancellationToken));
            Assert.AreEqual(JsonRpcErrorCodes.DeadlineExceeded, timeout.Code);
        }
    }

    /// <summary>The first watch never answers, so the client needs another one, and keeps the first one that answers until the end of the change.</summary>
    /// <remarks>The number of watches proves nothing: a new one needs a connection, and when this takes too long, the client is right to try once more. So each state tells which watch it is from.</remarks>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ASilentFirstWatch_IsReplaced()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        _settings.OnWatch = static count => count == 1 ? Task.Delay(Timeout.Infinite) : Task.CompletedTask;
        _settings.OnState = static (state, watch) => state with { Notice = $"watch {watch}" };

        // The change goes on when a watch has answered, so this watch still has to tell the end.
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _settings.OnTry = () => answered.Task;
        var steps = new List<(string Step, string? Watch)>();
        SettingsOutcome outcome = await machine.Device.ChangeSettingsAsync(FakeSettings.Time, "1-1", s_edits, new SettingsChangeOptions
        {
            OnStep = state =>
            {
                steps.Add((state.Step, state.Notice));
                answered.TrySetResult();
            },
        }, TestContext.CancellationToken);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.HasCount(1, _settings.Requests);
        Assert.AreSequenceEqual(["starting", "saved"], steps.Select(static step => step.Step));
        Assert.AreEqual(steps[0].Watch, steps[1].Watch, "The client has replaced a watch that had answered.");
        Assert.AreNotEqual("watch 1", steps[0].Watch);
    }

    /// <summary>The first answer also needs a connection, and a slow one has as much time as for each other call. Otherwise nobody could confirm a change over it.</summary>
    [TestMethod]
    public async Task ASlowFirstWatch_IsNotReplaced()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        await using var device = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions());
        _settings.OnWatch = static count => count == 1 ? Task.Delay(TimeSpan.FromSeconds(6)) : Task.CompletedTask;
        SettingsOutcome outcome = await device.ChangeSettingsAsync(FakeSettings.Network, "1-1", s_edits, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result);
        Assert.HasCount(1, _settings.Watching);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ALatePersonCannotKeepTheCallOrConfirmAfterItsEnd(bool cancel)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        using var stop = new CancellationTokenSource();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<SettingsOutcome> change = machine.Device.ChangeSettingsAsync(FakeSettings.Display, "1-1", s_edits, new SettingsChangeOptions
        {
            AskPerson = (_, _) =>
            {
                if (cancel) stop.Cancel();
                else _settings.Expire();
                asked.SetResult();
                return answer.Task;
            },
        }, stop.Token);
        try
        {
            // The call has all its connections now, so the rest is quick.
            await Task.WhenAny(asked.Task, change);
            if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => change.WaitAsync(TimeSpan.FromSeconds(4)));
            else Assert.AreEqual(SettingsResult.Undone, (await change.WaitAsync(TimeSpan.FromSeconds(4))).Change?.Result);
        }
        finally
        {
            answer.SetResult(true);
        }
        Assert.IsEmpty(_settings.Confirmed);
    }

    [TestMethod]
    public async Task ConfirmForAScreen_CannotConfirmANetworkTrial()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: _settings);
        const string id = "00000000000000000000000000000001";
        Assert.IsEmpty(await _settings.ChangeAsync(new(id, FakeSettings.Network, "1-1", s_newAddress), default));
        await foreach (SettingsChange state in machine.Device.Open<ISettings>().WatchChangeAsync(id, TestContext.CancellationToken))
        {
            if (state.NeedsConfirmation) break;
        }
        foreach (string group in new[] { FakeSettings.Display, FakeSettings.Network })
        {
            JsonRpcException refusal = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.ConfirmSettingsAsync(group, id, TestContext.CancellationToken));
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, refusal.Code);
        }
        Assert.IsEmpty(_settings.Confirmed);
        _settings.Expire();
    }

    /// <summary>Connects a PC that reaches the machine at two addresses, each with a port of its own. With another key, the new address belongs to another computer.</summary>
    private MelodyDevice CreateDevice(PairedMachine machine, Cable old, Cable @new, string? newKey = null)
    {
        const string Path = "cards/52:54:00:12:34:56/address";
        _settings.Values = ([new(Path, $"\"{OldAddress}/24\"", "machine")], [new(Path, $"\"{NewAddress}/24\"", "machine")]);
        KnownDevice known = machine.Known with { Port = old.Port };
        return new MelodyDevice(known, machine.Key, new MelodyDeviceOptions { FindAt = address => address.Equals(IPAddress.Parse(NewAddress)) ? known with { Port = @new.Port, MachineKey = newKey ?? known.MachineKey } : throw new InvalidOperationException($"{address} is not new.") });
    }

    /// <summary>Lets the machine take a request, and ends the connection before the answer.</summary>
    private void LoseFirstAnswer(PairedMachine machine, Action? onSecond = null)
    {
        int count = 0;
        _settings.Answer = async request =>
        {
            if (++count == 1)
            {
                _ = Task.Run(machine.RestartAsync, CancellationToken.None);
                await Task.Delay(Timeout.Infinite, TestContext.CancellationToken);
            }
            onSecond?.Invoke();
            return [];
        };
    }
}
