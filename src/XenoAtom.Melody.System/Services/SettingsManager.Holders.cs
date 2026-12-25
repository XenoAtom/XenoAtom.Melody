// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// Who has the groups of settings, and uses their values: a service of the plan, or System itself. This is all in which the two differ. The gate, the checks, the questions to a person, the files and the
// steps of a change are the same for both.
internal sealed partial class SettingsManager
{
    // The entries of a plan do not change, and a client without any permission can ask for the groups as often as it likes. A holder is the same object as long as the plan has the same version of a service.
    private readonly ConditionalWeakTable<ServiceEntry, Holder> _services = [];
    private readonly SystemHolder? _system;

    private IEnumerable<Holder> GetHolders()
    {
        IEnumerable<Holder> services = _manager.Plan.Services.Select(GetHolder);
        return _system is null ? services : services.Append(_system);
    }

    private Holder GetHolder(ServiceEntry service) => _services.GetValue(service, service => new ServiceHolder(this, service));

    private Holder? FindHolder(string group) => GetHolders().FirstOrDefault(holder => holder.Declared.ContainsKey(group));

    /// <summary>Gets whether the settings that a request has read still belong to the same version and the same owner.</summary>
    private bool IsCurrent(Loaded loaded) => ReferenceEquals(FindLoaded(loaded.Holder), loaded) && GetHolders().Contains(loaded.Holder);

    /// <summary>Lets System use its own settings. What is wrong in them does not count, as at the start of a service. It has to end before the first service starts, because each process gets the name and the time zone of the machine at its start.</summary>
    internal async Task StartSystemAsync()
    {
        if (_system is null) return;
        string values = "{}";
        try
        {
            values = (await GetForStartAsync(_system, _system.Process))[MachineService.Group];
        }
        catch (Exception exception) when (exception is TimeoutException or JsonRpcException)
        {
            // Such as after a long pause of a virtual machine. The machine has to start.
            Log.Error($"The settings {MachineService.Group} do not count until the next start of the machine: {exception.Message}");
        }
        _system.Start(values);
    }

    /// <summary>Who has groups of settings.</summary>
    private abstract class Holder
    {
        /// <summary>Gets the id of the service. For System, it is the name of its group.</summary>
        internal abstract string Id { get; }

        /// <summary>Gets the schema of each group, by its name.</summary>
        internal abstract IReadOnlyDictionary<string, JsonElement> Declared { get; }

        /// <summary>Gets the groups.</summary>
        internal abstract SettingsSchema[] Schemas { get; }

        /// <summary>Gets to whom the values belong now.</summary>
        internal abstract SettingsOwner Owner { get; }

        /// <summary>Gets the one that checks and converts values now, or <see langword="null"/> when there is none that is ready.</summary>
        internal abstract IMelodyProcess? Process { get; }

        /// <summary>Gets whether it does not work now, and its next start can have other values.</summary>
        internal abstract bool HasFailed { get; }

        /// <summary>Finds out why nobody may get the texts of the passwords now, or <see langword="null"/>. Only the version of a service that the image has gets them, when the image has allowed it.</summary>
        /// <returns>The reason in a sentence for a person.</returns>
        internal abstract string? FindSecretsProblem();

        /// <summary>Gets what the image sets for a group. It is <see cref="JsonValueKind.Undefined"/> when this is nothing.</summary>
        internal abstract JsonElement GetImageValues(string group);

        /// <summary>Gets whether a process starts now, and waits for its values.</summary>
        internal abstract bool IsStarting(IMelodyProcess process);

        /// <summary>Gets whether what a process does, or does not do, says something about the next one.</summary>
        internal abstract bool IsWanted(IMelodyProcess process);

        /// <summary>Gets whether a new process would inherit values that have not been saved yet.</summary>
        internal virtual bool DelaysLaunches => false;

        /// <summary>Checks and uses a file that has changed outside System. A service does this at its next start.</summary>
        internal virtual Task ReloadAsync() => Task.CompletedTask;

        /// <summary>Uses the values of a change that are not saved, and waits until it is sure that they work.</summary>
        /// <returns>Why they do not, or <see langword="null"/>.</returns>
        internal abstract Task<string?> TryAsync(Trial trial);

        /// <summary>Gets whether the values on trial still work.</summary>
        internal abstract bool Works(Trial trial);

        /// <summary>Goes on with the values of a trial, which are saved now.</summary>
        /// <returns><see langword="false"/> when they do not work any more. Then <see cref="StartAgainAsync"/> has to follow.</returns>
        internal abstract bool Keep(Trial trial);

        /// <summary>Uses what is saved: in the process that runs when the group is live and this works, and otherwise in a new one.</summary>
        /// <returns>Why this does not work, or <see langword="null"/>.</returns>
        internal abstract Task<string?> StartAgainAsync(Trial trial);
    }

    /// <summary>A service of the plan. It gets its values at the start of its process, so each change starts it again, except one in a live group and one that it has asked for itself.</summary>
    private sealed class ServiceHolder(SettingsManager settings, ServiceEntry service) : Holder
    {
        private readonly ServiceManager _manager = settings._manager;

        internal override string Id => service.Id;

        internal override IReadOnlyDictionary<string, JsonElement> Declared => service.Manifest.Settings;

        internal override SettingsSchema[] Schemas => field ??= service.Manifest.ReadSettings();

        internal override SettingsOwner Owner => settings._findOwner(Id);

        internal override IMelodyProcess? Process => ReferenceEquals(_manager.Plan.Find(Id), service) ? _manager.GetReadyProcess(Id)?.Control : null;

        internal override bool HasFailed => _manager.Explain(Id, 0).Status.State is ServiceState.Failed or ServiceState.Backoff;

        internal override string? FindSecretsProblem()
        {
            // A name proves nothing: another version of the plan, a deployed one or a package can have the same.
            SettingsOwner owner = Owner;
            if (owner.IsTemporary || !ReferenceEquals(_manager.Plan.Find(Id), service)) return $"The version of {Id} that runs was deployed from the PC, so it gets no password of this machine.";
            return owner.Signer == ServiceRule.ImageSigner && _manager.Policy.Find(Id) is { Secrets: true, Signer: ServiceRule.ImageSigner } ? null : $"The image does not allow {Id} to have a password.";
        }

        internal override JsonElement GetImageValues(string group) => service.Settings.GetValueOrDefault(group);

        internal override bool IsStarting(IMelodyProcess process) => _manager.IsStarting(service, process);

        internal override bool IsWanted(IMelodyProcess process) => _manager.IsWanted(service, process);

        internal override Task<string?> TryAsync(Trial trial)
        {
            IMelodyProcess? running = trial.Own?.Process ?? FindLive(trial.Loaded, trial.Group, trial.Candidate.Merged);
            trial.Launch = running is null ? new ServiceTrial((_, process) => settings.GetForTrialAsync(trial, process)) : new ServiceTrial();
            return settings.WaitUntilItWorksAsync(trial, trial.Launch, running);
        }

        internal override bool Works(Trial trial) => trial.Launch is { } launch && _manager.IsReady(Id, launch);

        internal override bool Keep(Trial trial)
        {
            if (_manager.EndTrial(Id, trial.Launch!) is not { } process) return false;
            _ = TellAsync(process.Control);
            return true;
        }

        internal override async Task<string?> StartAgainAsync(Trial trial) => await settings.GoBackAsync(trial) ? null : await settings.StartAgainAsync(Id, trial.Author.By);

        /// <summary>Tells the process that it can keep what comes from its settings. One that ends now starts again with them.</summary>
        private static async Task TellAsync(IMelodyProcess process)
        {
            try
            {
                await process.KeepSettingsAsync(CancellationToken.None);
            }
            catch (JsonRpcException)
            {
                // The connection has ended, and the manager learns that itself.
            }
        }
    }

    /// <summary>System, for the settings of the machine itself. It uses other values at once, and has no process that could fail with them.</summary>
    private sealed class SystemHolder(SettingsManager settings, MachineService machine) : Holder
    {
        internal override string Id => MachineService.Group;

        internal override IReadOnlyDictionary<string, JsonElement> Declared => MachineService.Declared;

        internal override SettingsSchema[] Schemas { get; } = [.. MachineService.Declared.Values.Select(SettingsSchema.Parse)];

        /// <summary>Gets the image as the owner: System is always a part of it.</summary>
        internal override SettingsOwner Owner => new(ServiceRule.ImageSigner, IsTemporary: false);

        internal override IMelodyProcess Process { get; } = new OwnProcess(machine);

        internal override bool HasFailed => false;

        internal override bool DelaysLaunches => true;

        internal override async Task ReloadAsync()
        {
            string values = (await settings.GetForStartAsync(this, Process))[Id];
            // During a trial, StartAgainAsync restores the checked values when the write fails.
            if (settings._trial is null) Start(values);
        }

        internal override string FindSecretsProblem() => "System itself has no password.";

        internal override JsonElement GetImageValues(string group) => default;

        internal override bool IsStarting(IMelodyProcess process) => true;

        internal override bool IsWanted(IMelodyProcess process) => true;

        internal void Start(string values)
        {
            if (machine.TryUse(values) is { } problem) Log.Error(problem);
            machine.Publish(values);
        }

        internal override Task<string?> TryAsync(Trial trial)
        {
            settings.SetStep(trial, Step.Starting, ReadyTimeout);
            return Task.FromResult(machine.TryUse(trial.Candidate.Merged.Values.ToJsonString()));
        }

        internal override bool Works(Trial trial) => true;

        internal override bool Keep(Trial trial)
        {
            machine.Publish(trial.Group.Merged.Values.ToJsonString());
            return true;
        }

        internal override Task<string?> StartAgainAsync(Trial trial)
        {
            // The disk can have other values now than before the change.
            string values = trial.Group.Merged.Values.ToJsonString();
            string? problem = machine.TryUse(values);
            machine.Publish(values);
            return Task.FromResult(problem);
        }

        /// <summary>Answers the questions about the settings as the process of a service does. System asks nothing else here.</summary>
        private sealed class OwnProcess(MachineService machine) : IMelodyProcess
        {
            public Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken) => Task.FromResult(machine.Check(values));

            public Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The settings '{group}' have none that is replaced.");

            public Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task StartAsync(StartInfo info, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task KeepSettingsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task AcceptAsync(string contract, int version, ServiceCaller caller, Linux.OwnedFd connection, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task StopAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }
}
