// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// The process that runs uses other values without a new start. This is the step Using of the table in SettingsManager.Changing, and all other steps are the same as for a change with a new start. There are two
// ways to the process: System sends the values of a live group, and a service gets those of its own change with the answer, see SettingsManager.Own. The old values of a live group go back in the first way.
internal sealed partial class SettingsManager
{
    /// <summary>How long the process has until it uses other values.</summary>
    internal static readonly TimeSpan UseTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Finds the process that can use other values of a group without a new start.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="group">The group.</param>
    /// <param name="values">The values.</param>
    /// <returns>The process, or <see langword="null"/> when the service has to start again: the group is not live, or the process would need a password that it does not have, or an old setting has to be converted at a start.</returns>
    private static IMelodyProcess? FindLive(Loaded loaded, Group group, MergedSettings values) =>
        group.Schema.IsLive && loaded.Holder.Process is { } process && group.Given is { } given && given.Process == process && values.Pending.Count == 0 && values.HasSamePasswords(given.Values) ? process : null;

    /// <summary>Lets the process that runs use the new values, and waits until it does. The process of <see cref="OwnChange"/> gets them with the answer to its request, which is sent after this has begun.</summary>
    /// <returns>Why it does not use them, or <see langword="null"/>.</returns>
    private async Task<string?> WaitUntilUsedAsync(Trial trial, ServiceTrial launch, IMelodyProcess process)
    {
        string service = trial.Loaded.Holder.Id;
        SetStep(trial, Step.Using, UseTimeout);
        if (!_manager.BeginTrial(service, process, launch)) return $"{service} has ended before it has used the new settings.";
        if (await UseAsync(trial, launch, process, trial.Candidate.Merged, "new", sends: trial.Own is null) is not var (what, why)) return null;
        return why is null ? $"{what}." : $"{what}: {why}";
    }

    /// <summary>Gives the old values back to the process on trial, which then goes on with them.</summary>
    /// <returns><see langword="false"/> when this is not possible. Then <see cref="StartAgainAsync"/> has to follow.</returns>
    private async Task<bool> GoBackAsync(Trial trial)
    {
        (Group group, string service) = (trial.Group, trial.Loaded.Holder.Id);
        if (trial.Launch is not { } launch || trial.Use is null || !_manager.IsReady(service, launch) || FindLive(trial.Loaded, group, group.Merged) is not { } process) return false;
        if (await UseAsync(trial, launch, process, group.Merged, "old", sends: true) is var (what, _))
        {
            Log.Warn($"{what}, so it starts again.");
            return false;
        }
        return trial.Loaded.Holder.Keep(trial);
    }

    /// <summary>Lets a process use values, and waits until it does.</summary>
    /// <returns><see langword="null"/> when it uses them. Otherwise what has happened, and the reason if there is one. The reason can repeat a private value of the service, so it is not for the log.</returns>
    private async Task<(string What, string? Why)?> UseAsync(Trial trial, ServiceTrial launch, IMelodyProcess process, MergedSettings values, string which, bool sends)
    {
        (Group group, string service) = (trial.Group, trial.Loaded.Holder.Id);
        var use = new ServiceUse(process, _time.GetElapsedTime(0) + UseTimeout);
        trial.Use = use;
        group.Given = (process, values);
        using var isOver = new CancellationTokenSource();
        if (sends) _ = SendAsync();
        await WaitAsync(Task.WhenAny((Task)use.Used, launch.Failed), UseTimeout);
        isOver.Cancel();
        if (use.Used.IsCompleted) return await use.Used is { } problem ? ($"{service} cannot use the {which} settings", SettingProblems.Shorten(problem.Length == 0 ? "It gives no reason." : problem, SettingProblems.MaxTextLength)) : null;
        return launch.Failed.IsCompleted ? ($"{service} has failed before it has used the {which} settings", await launch.Failed) : ($"{service} has not used the {which} settings after {UseTimeout.TotalSeconds:0} seconds", null);

        async Task SendAsync()
        {
            string? problem;
            try
            {
                // The answer to the request of the client passes this service.
                if (DeploymentManager.IsDoor(service)) await Task.Delay(DeploymentManager.AnswerTime, _time, isOver.Token);
                problem = await process.UseSettingsAsync(group.Schema.Name, values.PublicValues, isOver.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (JsonRpcException exception)
            {
                // The manager soon knows how the process has ended.
                if (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.Cancelled) return;
                problem = exception.Message;
            }
            _ = TryAnswer(trial, use, problem);
        }
    }

    /// <summary>Takes the answer of a process. Only the first one for the values that it has to use now counts, and only as long as System waits for it.</summary>
    /// <param name="trial">The change.</param>
    /// <param name="use">What the answer is about.</param>
    /// <param name="problem">Why the process cannot use the values, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> when it does not count.</returns>
    private bool TryAnswer(Trial trial, ServiceUse use, string? problem)
    {
        // The timer can be late.
        if (_trial != trial || trial.Use != use || use.Used.IsCompleted || GetSecondsLeft(use.End) == 0 || !trial.Loaded.Holder.Works(trial)) return false;
        trial.Launch!.ReadyAt = _time.GetTimestamp();
        use.SetUsed(problem);
        return true;
    }

    /// <summary>A process that has to use other values while it runs.</summary>
    /// <param name="process">The process.</param>
    /// <param name="end">Until when, on the clock since the start of the machine.</param>
    private sealed class ServiceUse(IMelodyProcess process, TimeSpan end)
    {
        private readonly TaskCompletionSource<string?> _used = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal IMelodyProcess Process => process;

        internal TimeSpan End => end;

        /// <summary>Gets why the process cannot use the values, or <see langword="null"/> when it does. The task ends when it has said so.</summary>
        internal Task<string?> Used => _used.Task;

        internal void SetUsed(string? problem) => _used.SetResult(problem);
    }
}
