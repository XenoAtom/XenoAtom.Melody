// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// What a group would have after a change. The preview, a change and a question to a person all use the same candidate, which is merged as the values of a normal start.
internal sealed partial class SettingsManager
{
    /// <summary>The greatest number of edits in one change.</summary>
    internal const int MaxEdits = 64;

    // The processes that still check values for a client, by the id of the service. One that never answers is asked for nothing else, and its next process begins again.
    private readonly Dictionary<string, (IServiceProcess Process, Task Done)> _checks = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken = default)
    {
        Loaded loaded = await LoadAsync(group);
        Group found = loaded.Find(group);
        string view = found.View;
        Candidate candidate = CreateCandidate(loaded, found, edits);
        if (candidate.Problems.Length > 0) return candidate.Problems;
        if (candidate.Hidden is { } hidden && FindRisk(loaded.Service, found.Schema) != SettingRisk.None) throw new JsonRpcException(SettingsErrorCodes.Hidden, hidden);

        // Without a process, only the schema can say something.
        if (_manager.GetReadyProcess(loaded.Service.Id) is not { } process) return [];
        SettingProblem[] problems = await CheckInServiceAsync(loaded.Service, process, candidate, waits: false).WaitAsync(cancellationToken);
        return FindService(group) is { } service && ReferenceEquals(FindLoaded(service), loaded) && found.View == view ? problems : throw CreateOldRevision(group);
    }

    /// <summary>What a group has after a change.</summary>
    /// <param name="Overrides">What the file would have.</param>
    /// <param name="Merged">What would count.</param>
    /// <param name="Problems">What is wrong with it, as far as System can say it alone.</param>
    private sealed record Candidate(JsonObject Overrides, MergedSettings Merged, SettingProblem[] Problems)
    {
        /// <summary>Gets why the change has no effect as long as the kernel command line stays, or <see langword="null"/>.</summary>
        internal string? Hidden { get; init; }

        /// <summary>Gets what would count without the kernel command line, when it hides the change.</summary>
        internal MergedSettings? Later { get; init; }
    }

    /// <summary>Applies all edits together to what this machine sets.</summary>
    /// <exception cref="JsonRpcException">There are no edits, or too many (<see cref="JsonRpcErrorCodes.InvalidParams"/>).</exception>
    private Candidate CreateCandidate(Loaded loaded, Group group, SettingEdit[] edits)
    {
        if (edits.Length is 0 or > MaxEdits || Array.IndexOf(edits, null) >= 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A change has 1 to {MaxEdits} edits.");
        var problems = new List<SettingProblem>();
        JsonObject below = new MergedSettings(group.Schema, ReadLayers(loaded.Service, group, group.Overrides, []).Where(static layer => layer.Source is SettingsLayers.Image), []).Values;
        return SettingsLayers.Apply(group.Schema, group.Overrides, below, edits, problems) is { } overrides ? CreateCandidate(loaded, group, overrides) : new Candidate(group.Overrides, group.Merged, Bound(problems));
    }

    /// <summary>Replaces all that this machine sets.</summary>
    private Candidate CreateCandidate(Loaded loaded, Group group, JsonObject overrides)
    {
        ServiceEntry service = loaded.Service;
        MergedSettings before = group.Merged, after = MergeAgain(overrides, hasCommandLine: true);
        var problems = new List<SettingProblem>(FindNew(after, before));

        // A change that makes it smaller helps, also when it is still too large.
        if (SettingsChecker.GetSizeInMessage(after.Values) > SettingsChecker.GetSizeInMessage(before.Values)
            && MessageSize(loaded.Groups.Select(other => other == group ? after : other.Merged)) > SettingsChecker.MaxBytes)
            problems.Add(new SettingProblem(string.Empty, $"With this change, the settings of {service.Id} would not fit into the {SettingsChecker.MaxBytes} bytes that a service can get at its start."));
        else if (GetSize(CreateState(loaded, group, overrides, after)) is var size and > MaxStateBytes && size > GetSize(CreateState(loaded, group, group.Overrides, before)))
            problems.Add(new SettingProblem(string.Empty, $"With this change, the settings would not fit into the {MaxStateBytes} bytes that an answer can have."));

        // A reset in rescue mode is for the next normal boot. No machine overrides count now.
        string[] hidden = Mode == SettingsMode.Rescue ? [] : [.. SettingsLayers.FindChanged(group.Schema, group.Overrides, overrides)
            .Where(target => after.Has(SettingsLayers.CommandLine, target)).Select(static target => target[0]).Distinct()];
        MergedSettings? later = null;
        if (hidden.Length > 0)
        {
            later = MergeAgain(overrides, hasCommandLine: false);
            problems.AddRange(FindNew(later, MergeAgain(group.Overrides, hasCommandLine: false)).Except(problems));
        }
        return new Candidate(overrides, after, Bound(problems))
        {
            Hidden = hidden.Length == 0 ? null : $"The kernel command line of this start sets {string.Join(" and ", hidden.Take(SettingProblems.MaxCount).Select(static path => $"'{path}'"))}, so the change counts only after a start without it.",
            Later = later,
        };

        MergedSettings MergeAgain(JsonObject values, bool hasCommandLine)
        {
            MergedSettings merged = Merge(service, group, values, hasCommandLine);
            merged.RefuseAgain(before);
            return merged;
        }

        // What was wrong before is not a mistake of this change.
        static IEnumerable<SettingProblem> FindNew(MergedSettings now, MergedSettings before) => now.LeftOut.Except(before.LeftOut).Select(static item => new SettingProblem(item.Path, item.Text));
    }

    /// <summary>
    /// Lets the process that runs check the values of a candidate, with one check at a time. The answer can be anything, and it can come after the end of the time.
    /// </summary>
    /// <param name="service">The service.</param>
    /// <param name="process">Its process, which is ready.</param>
    /// <param name="candidate">The values.</param>
    /// <param name="waits">Whether to wait for the end of another check, instead of a refusal.</param>
    /// <returns>What is wrong with the values.</returns>
    /// <exception cref="JsonRpcException">Another check runs (<see cref="SettingsErrorCodes.Busy"/>), or there is no answer in time or none any more (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private async Task<SettingProblem[]> CheckInServiceAsync(ServiceEntry service, IServiceProcess process, Candidate candidate, bool waits)
    {
        long since = _time.GetTimestamp();
        using var isOver = new CancellationTokenSource(CheckTimeout, _time);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task answer = Task.CompletedTask;
        try
        {
            while (_checks.TryGetValue(service.Id, out (IServiceProcess Process, Task Done) other) && other.Process == process)
            {
                if (!waits) throw new JsonRpcException(SettingsErrorCodes.Busy, $"{service.Id} still checks other values. Try again.");
                await other.Done.WaitAsync(isOver.Token);
                VerifyProcess();
            }
            _checks[service.Id] = (process, done.Task);
            foreach (MergedSettings settings in candidate.Later is { } later ? (MergedSettings[])[candidate.Merged, later] : [candidate.Merged])
            {
                // Nobody sets anything, and the service knows its defaults.
                if (settings.Values.Count == 0) continue;
                Task<SettingProblem[]> checking = AskAsync(process, settings);
                answer = checking;
                SettingProblem[] problems = ReadAnswer(settings.Schema, await checking.WaitAsync(isOver.Token));
                VerifyProcess();
                if (problems.Length > 0) return problems;
            }
            return [];
        }
        catch (Exception exception) when (exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service.Id} has not checked the values within {CheckTimeout.TotalSeconds:0} seconds.");
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
        {
            throw CreateEnded();
        }
        finally
        {
            _ = ReleaseAsync();
        }

        void VerifyProcess()
        {
            // A completed task can win WaitAsync even when the time is already over.
            if (_time.GetElapsedTime(since) >= CheckTimeout) throw new OperationCanceledException(isOver.Token);
            if (_manager.IsStopping || !ReferenceEquals(_manager.Plan.Find(service.Id), service) || _manager.GetReadyProcess(service.Id) != process) throw CreateEnded();
        }

        JsonRpcException CreateEnded() => new(JsonRpcErrorCodes.WrongState, $"{service.Id} has ended while it checked the values.");

        // Not before the process has answered: otherwise each new request would add one to those that it still has to do.
        async Task ReleaseAsync()
        {
            await answer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (_checks.TryGetValue(service.Id, out (IServiceProcess Process, Task Done) own) && own.Done == done.Task) _checks.Remove(service.Id);
            done.SetResult();
        }
    }

    private static async Task<SettingProblem[]> AskAsync(IServiceProcess process, MergedSettings settings)
    {
        try
        {
            return await process.Control.CheckSettingsAsync(settings.Schema.Name, settings.Values.ToJsonString(), CancellationToken.None);
        }
        catch (JsonRpcException exception) when (exception.Code is not (JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Unavailable))
        {
            return [new SettingProblem(string.Empty, exception.Code == JsonRpcErrorCodes.NotFound ? "The program has no such settings." : "The service could not check these values.")];
        }
    }

    /// <summary>Reads the answer of a process, which can be anything.</summary>
    private static SettingProblem[] ReadAnswer(SettingsSchema schema, SettingProblem?[]? problems)
    {
        if (problems is null) return [new SettingProblem(string.Empty, "The service refuses the values, and gives no reason.")];
        return Bound(problems.Select(problem =>
        {
            string path = problem?.Path ?? string.Empty, text = problem?.Text ?? string.Empty;

            // A path that the group does not have would lead a person nowhere.
            if (SettingPath.Parse(path) is not { } names || schema.Root.Find(names[0]) is null) path = string.Empty;
            return new SettingProblem(path, string.IsNullOrWhiteSpace(text) ? "The service refuses this, and gives no reason." : text);
        }));
    }

    /// <summary>All problems of an answer fit into a message.</summary>
    private static SettingProblem[] Bound(IEnumerable<SettingProblem> problems) => 
        [.. problems.Take(SettingProblems.MaxCount).Select(static problem => new SettingProblem(SettingProblems.Shorten(problem.Path, MergedSettings.MaxPathLength), SettingProblems.Shorten(problem.Text, SettingProblems.MaxTextLength)))];

    private static JsonRpcException CreateOldRevision(string group) => new(SettingsErrorCodes.OldRevision, $"The settings of {group} have changed since they were read. Read them again.");
}
