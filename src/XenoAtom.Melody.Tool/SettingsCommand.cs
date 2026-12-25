// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

/// <summary>A group of settings: what it can have, and what counts now.</summary>
/// <param name="Schema">Its JSON Schema, with the type, the limits, the default and the description of each setting.</param>
/// <param name="State">What counts now, with the view that a change needs.</param>
internal sealed record SettingsView(JsonElement Schema, SettingsState State);

/// <summary>
/// The commands <c>melody settings</c>. A change is tried first, and this PC follows it to its end. What only a person can decide is asked at the terminal, and no option answers it.
/// </summary>
internal static partial class SettingsCommand
{
    private const string NobodyIsAsked = "Nothing was changed, and nobody is asked.";

    public static Task<int> ListAsync(ToolRun run) => RunAsync(run, async device =>
    {
        run.Write(await device.ListSettingsGroupsAsync(run.CancellationToken), ToolJson.Indented.SettingsGroupArray, ToolText.Format);
        return 0;
    });

    public static Task<int> GetAsync(ToolRun run, string group) => RunAsync(run, async device =>
    {
        run.Write(await ReadAsync(device, group, run.CancellationToken), ToolJson.Indented.SettingsView, ToolText.Format);
        return 0;
    });

    /// <summary>Gives settings other values.</summary>
    /// <param name="run">The run.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="assignments">For each setting its path, an equals sign and the value as a text. For a password only its path.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static Task<int> SetAsync(ToolRun run, string group, IReadOnlyList<string> assignments, string? reason) => RunAsync(run, async device =>
    {
        SettingsView view = await ReadAsync(device, group, run.CancellationToken);
        var secrets = new List<(string Path, SettingNode Type)>();
        SettingEdit[] edits = CreateEdits(view.Schema, group, assignments, secrets);
        if (secrets.Count == 0) return await ChangeAsync(run, device, view.State, edits, reason);
        SettingPassword[] passwords = await AskForPasswordsAsync(run, device, secrets);

        // Nobody else can allow it with a question, because a question would show it.
        return await ChangeAsync(run, device, view.State, options => device.SetPasswordsAsync(group, view.State.View, edits, passwords, options, run.CancellationToken), propose: null, reason, [.. secrets.Select(static secret => secret.Path)]);
    });

    /// <summary>Asks the person at the terminal for passwords. There is no other way in: whoever lists the processes sees an argument, the shell remembers it, and a script or an agent keeps what it sends.</summary>
    /// <exception cref="MelodyDeviceException">Nobody is there, or a text cannot be a password.</exception>
    private static async Task<SettingPassword[]> AskForPasswordsAsync(ToolRun run, MelodyDevice device, List<(string Path, SettingNode Type)> secrets)
    {
        if (!run.CanAsk) throw new MelodyDeviceException("Only a person at a terminal can type a password.", "Run this command yourself at a terminal, without '--json' and without a pipe.");
        run.Tell($"{device.Name} saves a password on its disk, which is not encrypted: whoever takes the disk can read it. Melody shows it to nobody, also not to you.");
        var passwords = new List<SettingPassword>();
        foreach ((string path, SettingNode type) in secrets)
        {
            string text = await run.AskForSecretAsync($"{ToolText.Clean(path)}, which the terminal does not show:") ?? "";
            if (SettingsChecker.FindSecretProblem(type, text) is { } problem) throw new MelodyDeviceException($"Nothing was changed.\n{path}: {problem}", "Do it again with another password.");

            // Nobody could find out later that a key was wrong.
            if (await run.AskForSecretAsync("The same again:") != text) throw new MelodyDeviceException("Nothing was changed. These were two different passwords.", "Do it again.");
            passwords.Add(new SettingPassword(path, text));
        }
        return [.. passwords];
    }

    /// <summary>Removes entries, or goes back to what the image or the service says.</summary>
    public static Task<int> EditAsync(ToolRun run, string group, SettingEditKind kind, IEnumerable<string> paths, string? reason) => RunAsync(run, async device =>
        await ChangeAsync(run, device, await device.GetSettingsAsync(group, run.CancellationToken), [.. paths.Select(path => new SettingEdit(path, kind))], reason));

    public static Task<int> ShowHistoryAsync(ToolRun run, string group) => RunAsync(run, async device =>
    {
        run.Write(await ReadHistoryAsync(device, group, run.CancellationToken), ToolJson.Indented.SettingsRevisionArray, ToolText.Format);
        return 0;
    });

    /// <summary>Brings an earlier version back.</summary>
    /// <param name="run">The run.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="revision">The version, or <see langword="null"/> for the one before.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static Task<int> UndoAsync(ToolRun run, string group, int? revision, string? reason) => RunAsync(run, async device =>
    {
        // The state comes first. When somebody changes the group before the history arrives, the machine refuses the old view.
        SettingsState before = await device.GetSettingsAsync(group, run.CancellationToken);
        int earlier = revision ?? FindEarlier(await ReadHistoryAsync(device, group, run.CancellationToken), group);
        return await ChangeAsync(run, device, before,
            options => device.UndoSettingsAsync(group, before.View, earlier, options, run.CancellationToken),
            () => device.ProposeUndoSettingsAsync(group, before.View, earlier, reason, run.CancellationToken), reason);
    });

    public static Task<int> ListProposalsAsync(ToolRun run) => RunAsync(run, async device =>
    {
        run.Write(await device.ListSettingsProposalsAsync(run.CancellationToken), ToolJson.Indented.SettingsProposalArray, ToolText.Format);
        return 0;
    });

    /// <summary>Shows a question to the person at the terminal, and makes the change when this person allows it.</summary>
    public static Task<int> AllowAsync(ToolRun run, int number) => RunAsync(run, async device =>
    {
        ThrowIfNobodyIsThere(run, "Only a person can allow a change.");
        SettingsQuestion question = await FindQuestionAsync(run, device, number);
        SettingsState before = await device.GetSettingsAsync(question.Proposal.Group, run.CancellationToken);
        run.Tell(ToolText.Format(question));
        if (!await run.AskAsync("Do you allow this change?"))
        {
            run.Tell($"Nothing was changed. The question stays open: 'melody settings refuse {number}' ends it.");
            return 1;
        }
        return await ChangeAsync(run, device, before, options => device.AllowSettingsAsync(question, options, run.CancellationToken), propose: null, reason: null);
    });

    public static Task<int> RefuseAsync(ToolRun run, int number) => RunAsync(run, async device =>
    {
        SettingsQuestion question = await FindQuestionAsync(run, device, number);
        await device.RefuseSettingsAsync(question, run.CancellationToken);
        run.Tell($"The question {number} about {ToolText.Clean(question.Proposal.Group)} is refused. Nothing was changed.");
        return 0;
    });

    private static async Task<SettingsQuestion> FindQuestionAsync(ToolRun run, MelodyDevice device, int number)
    {
        try
        {
            return await device.GetSettingsProposalAsync(number, run.CancellationToken);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            throw await ExplainAsync(exception, device, run.CancellationToken, isQuestion: true);
        }
    }

    internal static async Task<SettingsView> ReadAsync(MelodyDevice device, string group, CancellationToken cancellationToken)
    {
        SettingsState state = await device.GetSettingsAsync(group, cancellationToken);
        return new SettingsView(JsonElement.Parse(await device.Open<ISettings>().DescribeAsync(group, cancellationToken)), state);
    }

    internal static async Task<SettingsRevision[]> ReadHistoryAsync(MelodyDevice device, string group, CancellationToken cancellationToken)
    {
        var history = new List<SettingsRevision>();
        await foreach (SettingsRevision revision in device.Open<ISettings>().GetHistoryAsync(group, cancellationToken)) history.Add(revision);
        return [.. history];
    }

    /// <summary>Finds the version before the current one.</summary>
    /// <exception cref="MelodyDeviceException">There is none.</exception>
    internal static int FindEarlier(SettingsRevision[] history, string group) => history.Length > 1 ? history[1].Revision
        : throw new MelodyDeviceException($"This machine has no earlier version of {group}.", $"'melody settings get {group}' shows what counts now.");

    /// <summary>Tells what to do after an error of <see cref="ISettings"/>.</summary>
    /// <param name="exception">What the machine has answered.</param>
    /// <param name="device">The machine.</param>
    /// <param name="cancellationToken">Cancels the check for an older machine.</param>
    /// <param name="isQuestion">Whether a missing item is a question rather than a group.</param>
    /// <returns>The error for a person or an agent.</returns>
    internal static async Task<MelodyDeviceException> ExplainAsync(JsonRpcException exception, MelodyDevice device, CancellationToken cancellationToken, bool isQuestion = false)
    {
        if (exception.Code == JsonRpcErrorCodes.NotFound && !await HasSettingsAsync())
        {
            return new MelodyDeviceException($"The version of Melody on {device.Name} has no melody.settings, so this version of 'melody' can neither show nor change its settings.",
                $"Install a newer image on it: 'melody update <folder> --device {device.Name}'. 'melody status' shows its version.", exception);
        }
        string? nextStep = exception.Code switch
        {
            SettingsErrorCodes.Busy => "Nothing was changed. Do it again when this has ended.",
            SettingsErrorCodes.OldRevision => "Nothing was changed. Look at what counts now, for example with 'melody settings get <group>', before you do it again.",
            SettingsErrorCodes.Hidden => "Nothing was changed. The kernel parameter melody.set counts more than this machine, so change the value there.",
            // Without quotes: an agent gets the names of its tools for quoted commands, and no tool asks a person.
            SettingsErrorCodes.NeedsPerson => $"Nothing was changed. At a terminal, the commands melody settings set, melody settings apply and melody settings undo offer to ask a person on another PC that {device.Name} lets in.",
            JsonRpcErrorCodes.Exhausted => "'melody settings proposals' shows the open questions. A person on another paired PC answers them.",
            JsonRpcErrorCodes.Denied when exception.Permission is null => "'melody pair list' shows the PCs that the machine lets in. Each of the others can do it.",
            JsonRpcErrorCodes.NotFound when isQuestion => "'melody settings proposals' shows the open questions.",
            JsonRpcErrorCodes.NotFound when device.Device.IsPossible => "'melody settings' lists the groups.",
            _ => null,
        };
        return nextStep is null ? device.Explain(exception) : new MelodyDeviceException(exception.Message, nextStep, exception);

        async Task<bool> HasSettingsAsync()
        {
            try
            {
                return await device.HasContractAsync("melody.settings", cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return true; // The error is known, also when nobody waits for a better reason.
            }
        }
    }

    private static async Task<int> RunAsync(ToolRun run, Func<MelodyDevice, Task<int>> command)
    {
        MelodyDevice device = await run.ConnectAsync();
        try
        {
            return await command(device);
        }
        catch (JsonRpcException exception)
        {
            throw await ExplainAsync(exception, device, run.CancellationToken);
        }
    }

    /// <summary>Reads the values with the types of the group.</summary>
    /// <param name="description">The schema of the group.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="assignments">What the person has written.</param>
    /// <param name="secrets">Gets the passwords for which the person has written only the path.</param>
    /// <exception cref="MelodyDeviceException">Something is wrong with them.</exception>
    private static SettingEdit[] CreateEdits(JsonElement description, string group, IReadOnlyList<string> assignments, List<(string Path, SettingNode Type)> secrets)
    {
        if (ToolText.FindSchema(description) is not { } schema)
            throw new MelodyDeviceException($"This version of 'melody' does not understand the settings of {group}.", "Install the version of the machine: 'melody status' shows it.");
        var problems = new List<SettingProblem>();
        var edits = new List<SettingEdit>();
        foreach (string assignment in assignments)
        {
            // A path has no equals sign.
            int end = assignment.IndexOf('=');
            (string path, string? text) = end < 0 ? (assignment, null) : (assignment[..end], assignment[(end + 1)..]);
            if (text is not "" && SettingsLayers.FindSecret(schema, path, out _) is { } secret)
            {
                if (text is null) secrets.Add(secret);
                else problems.Add(new SettingProblem(secret.Path, "Other programs can read this argument, so leave the text of a password out. Write only its path, and this command asks for it."));
            }
            else if (text is null) problems.Add(new SettingProblem(path, "This has no value. Write an equals sign and the value behind it."));
            else if (SettingsLayers.CreateEdit(schema, path, text, problems) is { } edit) edits.Add(edit);
        }
        return problems.Count == 0 ? [.. edits] : throw new MelodyDeviceException($"Nothing was changed.\n{string.Join('\n', problems)}", $"'melody settings get {group}' shows the settings.");
    }

    private static Task<int> ChangeAsync(ToolRun run, MelodyDevice device, SettingsState before, SettingEdit[] edits, string? reason) => ChangeAsync(run, device, before,
        options => device.ChangeSettingsAsync(before.Group, before.View, edits, options, run.CancellationToken),
        () => device.ProposeSettingsAsync(before.Group, before.View, edits, reason, run.CancellationToken), reason);

    /// <summary>Makes a change, and writes what has become of it.</summary>
    private static async Task<int> ChangeAsync(ToolRun run, MelodyDevice device, SettingsState before, Func<SettingsChangeOptions, Task<SettingsOutcome>> change, Func<Task<SettingsOutcome>>? propose, string? reason, params string[] passwords)
    {
        string? risk = FindRisk(await device.ListSettingsGroupsAsync(run.CancellationToken), before.Group);
        return WriteOutcome(run, before, await FollowAsync(run, device, before.Group, risk, change, propose, reason), passwords);
    }

    private static int WriteOutcome(ToolRun run, SettingsState before, SettingsOutcome? outcome, params string[] passwords)
    {
        if (outcome is null) run.Tell(NobodyIsAsked);
        else run.Write(outcome, ToolJson.Indented.SettingsOutcome, result => ToolText.Format(result, before, passwords));
        return IsSaved(outcome) ? 0 : 1;
    }

    private static bool IsSaved(SettingsOutcome? outcome) => outcome?.Change?.Result == SettingsResult.Saved;

    private static string? FindRisk(SettingsGroup[] groups, string group) => Array.Find(groups, item => item.Name == group)?.Risk;

    /// <summary>Makes a change, and follows it to its end. It asks the person at the terminal what only a person can decide.</summary>
    /// <param name="run">The run.</param>
    /// <param name="device">The machine.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="risk">What a wrong value can break, or <see langword="null"/> when the machine does not have the group.</param>
    /// <param name="change">Makes the change.</param>
    /// <param name="propose">Asks a person on another PC for the change, or <see langword="null"/> when a person has allowed it already.</param>
    /// <param name="reason">Why, or <see langword="null"/>.</param>
    /// <returns>What has become of it, or <see langword="null"/> when only another person could allow it, and the one at the terminal does not want to ask.</returns>
    private static async Task<SettingsOutcome?> FollowAsync(ToolRun run, MelodyDevice device, string group, string? risk, Func<SettingsChangeOptions, Task<SettingsOutcome>> change, Func<Task<SettingsOutcome>>? propose, string? reason)
    {
        bool losesScreen = risk == nameof(SettingRisk.LosesScreen);

        // Without an answer, the change would only go back after a minute.
        if (NeedsPersonAtScreen(run, risk)) ThrowIfNobodyIsThere(run, "After this change, a person has to see that the screen still works.");
        SettingsOutcome outcome;
        try
        {
            outcome = await change(new SettingsChangeOptions { Reason = reason, OnStep = TellStep, AskPerson = run.CanAsk ? AskAsync : null });
        }
        catch (JsonRpcException exception) when (exception.Code == SettingsErrorCodes.NeedsPerson && propose is not null && run.CanAsk)
        {
            // Asking does not need a claim. Even the first prompt can be left open indefinitely.
            await device.ReleaseAsync(run.CancellationToken);
            run.Tell(ToolText.Clean(exception.Message));
            if (!await run.AskAsync($"Ask a person on another PC that {device.Name} lets in?")) return null;
            outcome = await propose();
            if (outcome.Change is { Result: SettingsResult.Running, Proposal: { } number })
            {
                run.Tell($"The question has the number {number}, and ends after ten minutes. A person on another paired PC answers it with: melody settings allow {number}\nThis waits for the answer. Ctrl+C ends only the wait, and the question stays.");
                outcome = await device.FollowSettingsAsync(group, outcome.Id, TellStep, run.CancellationToken);
            }
        }
        return outcome;

        void TellStep(SettingsChange state)
        {
            if (state.Result == SettingsResult.Running) run.Tell($"  {ToolText.Clean(state.Step)}");
        }

        async Task<bool> AskAsync(SettingsChange state, CancellationToken cancellationToken)
        {
            bool isKept = await run.AskAsync(losesScreen ? "Do you see the screen? Keep the change?" : "Does everything still work? Keep the change?", cancellationToken);
            if (!isKept) run.Tell($"The settings from before come back by themselves, in {state.SecondsLeft} seconds at most.");
            return isKept;
        }
    }

    private static bool NeedsPersonAtScreen(ToolRun run, string? risk) => risk == nameof(SettingRisk.LosesScreen) && !run.CanAsk;

    private static void ThrowIfNobodyIsThere(ToolRun run, string why)
    {
        if (!run.CanAsk) throw new MelodyDeviceException(why, "Run this command yourself at a terminal, without '--json'. No option answers the question.");
    }
}
