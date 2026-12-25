// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

// What a group would have after a change. The preview, a change and a question to a person all use the same candidate, which is merged as the values of a normal start.
internal sealed partial class SettingsManager
{
    /// <summary>The greatest number of edits in one change.</summary>
    internal const int MaxEdits = 64;

    // The processes that still check values for a client, by the id of the service. One that never answers is asked for nothing else, and its next process begins again.
    private readonly Dictionary<string, (IMelodyProcess Process, Task Done)> _checks = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<SettingProblem[]> CheckAsync(string group, SettingEdit[] edits, CancellationToken cancellationToken = default)
    {
        Loaded loaded = await LoadAsync(group);
        Group found = loaded.Find(group);
        string view = found.View;
        SettingProblem[] problems = await CheckAsync().WaitAsync(cancellationToken);
        ThrowIfOld();
        return problems;

        void ThrowIfOld()
        {
            if (found.View != view || !IsCurrent(loaded)) throw CreateOldRevision(group);
        }

        async Task<SettingProblem[]> CheckAsync()
        {
            using var check = new ServiceCheck(this, loaded, waits: false, ThrowIfOld);
            Candidate candidate = await CreateCandidateAsync(loaded, found, edits, check);
            if (candidate.Problems.Length > 0) return candidate.Problems;
            if (candidate.Hidden is { } hidden && FindRisk(loaded.Holder, found.Schema) != SettingRisk.None) throw new JsonRpcException(SettingsErrorCodes.Hidden, hidden);

            // Without a process, only the schema can say something.
            return check.Process is null ? [] : await CheckInServiceAsync(candidate, check);
        }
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

        /// <summary>Gets the new passwords, by the numbers that <see cref="Overrides"/> has for them.</summary>
        internal IReadOnlyDictionary<int, NewSecret> NewSecrets { get; init; } = s_noSecrets;

        /// <summary>Gets what the client has to know although nothing is wrong, or <see langword="null"/>.</summary>
        internal string? Notice { get; init; }
    }

    private static readonly Dictionary<int, NewSecret> s_noSecrets = [];

    /// <summary>Applies all edits together to what this machine sets.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="group">The group.</param>
    /// <param name="edits">The edits, which have no password.</param>
    /// <param name="check">Asks the process that runs.</param>
    /// <param name="passwords">The passwords that a person has typed for the same change. They count after the edits, so the entry of a new password can be new too.</param>
    /// <exception cref="JsonRpcException">There are no edits, or too many (<see cref="JsonRpcErrorCodes.InvalidParams"/>). Or the service has to convert old settings first, and cannot do so now, or it cannot have a
    /// password (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private async Task<Candidate> CreateCandidateAsync(Loaded loaded, Group group, SettingEdit[] edits, ServiceCheck check, params SettingPassword[] passwords)
    {
        if (edits.Length + passwords.Length is 0 or > MaxEdits || Array.IndexOf(edits, null) >= 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A change has 1 to {MaxEdits} edits.");
        var problems = new List<SettingProblem>();
        problems.AddRange(edits.Where(static edit => HasSecretNumber(edit.Value)).Select(static edit => new SettingProblem(edit.Path, NoNumbers)));
        if (problems.Count > 0) return CreateRefusal(group, problems);

        // An entry can change only when its dictionary is known. Unrelated settings of a weaker source can stay hidden.
        string[] converted = [.. edits.Select(static edit => SettingPath.Parse(edit.Path)).OfType<string[]>()
            .Where(names => names.Length > 1 && group.Schema.Root.Find(names[0])?.Type.Shape == SettingShape.Dictionary && SettingsLayers.GetOld(group.Schema, names[0]).Any())
            .Select(static names => names[0]).Distinct()];
        if (Mode == SettingsMode.Rescue && Array.Find(converted, name => SettingsLayers.HasOnlyOld(group.Schema, group.Overrides, name)) is { } whole)
            return CreateRefusal(group, [new SettingProblem(whole, "This machine sets this with an old setting. In the rescue mode, it can only be reset as a whole.")]);
        MergedSettings below = Merge(loaded.Holder, group, group.Overrides, upTo: SettingsLayers.Image), own = Merge(loaded.Holder, group, group.Overrides, upTo: SettingsLayers.Machine);
        if (converted.Length > 0)
        {
            await ConvertAsync(group, below, check, converted);
            await ConvertAsync(group, own, check, converted);
            if (check.Process is null && below.Pending.Concat(own.Pending).Concat(group.Merged.Pending).FirstOrDefault(conversion => converted.Contains(conversion.Name)) is { } pending)
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{loaded.Holder.Id} has not converted its old settings {pending.Old} yet, so an entry of '{pending.Name}' cannot change. Start it first.");
        }
        if (SettingsLayers.Apply(group.Schema, group.Overrides, below.Values, edits, problems, own.GetConverted(SettingsLayers.Machine)) is not { } overrides) return CreateRefusal(group, problems);
        SettingsLayers.RestoreSecrets(group.Schema, overrides, group.Overrides, NoPassword, problems);
        IReadOnlyDictionary<int, NewSecret> secrets = s_noSecrets;
        if (problems.Count == 0 && passwords.Length > 0) secrets = AddPasswords(loaded.Holder, group, ref overrides, below.Values, passwords, problems);
        return problems.Count == 0 ? await CreateCandidateAsync(loaded, group, overrides, check, secrets) : CreateRefusal(group, problems);
    }

    private const string NoPassword = "There is no password here that could stay. A person can set one, for example with 'melody settings set'. Without a password, this is null.",
        NoNumbers = "Only System uses the numbers of passwords. { \"$secret\": true } says that the present password stays.";

    /// <summary>Gives each new password a number, and puts it into the values.</summary>
    /// <param name="holder">Who has the group.</param>
    /// <param name="group">The group.</param>
    /// <param name="overrides">What this machine would set with the other edits of the change. It gets the numbers too.</param>
    /// <param name="below">What the image sets.</param>
    /// <param name="passwords">The passwords.</param>
    /// <param name="problems">Gets what is wrong, without a text of a password.</param>
    /// <returns>The passwords by their numbers.</returns>
    /// <exception cref="JsonRpcException">The service cannot have a password (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private Dictionary<int, NewSecret> AddPasswords(Holder holder, Group group, ref JsonObject overrides, JsonObject below, SettingPassword[] passwords, List<SettingProblem> problems)
    {
        if (holder.FindSecretsProblem() is { } withheld) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, withheld);
        SettingsSchema schema = group.Schema;
        int last = group.Secrets.Last;
        if (last > SecretReference.MaxNumber - passwords.Length) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, group.Secrets.Problem ?? "System has no number any more for another password.");

        // No password of an earlier version has one of these numbers.
        var texts = new Dictionary<int, string>();
        var edits = new List<SettingEdit>();
        foreach (SettingPassword password in passwords)
        {
            if (SettingsLayers.FindSecret(schema, password.Path, out string? problem) is not { } secret) problems.Add(new SettingProblem(password.Path, problem!));
            else if (SettingsChecker.FindSecretProblem(secret.Type, password.Text) is { } wrong) problems.Add(new SettingProblem(secret.Path, wrong));
            else
            {
                texts.Add(++last, password.Text);
                edits.Add(new SettingEdit(secret.Path, SettingEditKind.Set, SecretReference.Create(last).ToJsonString()));
            }
        }
        if (problems.Count > 0 || SettingsLayers.Apply(schema, overrides, below, edits, problems) is not { } result) return [];
        overrides = result;

        // What a password is for are the values that count. For a setting, they can come from the image too.
        SettingsLayer[] layers = ReadLayers(holder, group, overrides, []);
        List<SecretPlace> places = SettingsLayers.FindSecrets(schema, SettingsLayers.Merge(schema, layers[..2]));
        JsonObject now = SettingsLayers.Merge(schema, layers);
        var secrets = new Dictionary<int, NewSecret>();
        foreach ((int number, string text) in texts)
        {
            string path = edits[secrets.Count].Path;
            if (places.Find(place => place.Number == number) is not { } place) problems.Add(new SettingProblem(path, "The other values that this machine sets here do not count, so a password cannot be set. Correct or reset them first."));
            else if (!place.IsInEntry && (place with { Record = now }).GetBinding() != place.GetBinding())
                problems.Add(new SettingProblem(path, "The kernel command line of this start sets something to which this password belongs. Set the password after a start without it."));
            else
            {
                secrets.Add(number, new NewSecret(place.Path, place.GetBinding(), text));
                continue;
            }
            return [];
        }
        return secrets;
    }

    /// <summary>Gets whether a client names a password by the number that only System uses.</summary>
    private static bool HasSecretNumber(string? json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json ?? "null");
            return SettingsLayers.HasSecretNumber(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Whoever reads the value refuses it.
            return false;
        }
    }

    /// <summary>Lets the process that runs convert the old settings of a candidate, and leaves out again what the service refuses now. Without a process, the old settings stay pending.</summary>
    /// <param name="group">The group.</param>
    /// <param name="settings">The candidate.</param>
    /// <param name="check">Asks the process.</param>
    /// <param name="names">The newer settings that count here, or <see langword="null"/> for all.</param>
    /// <exception cref="JsonRpcException">See <see cref="ServiceCheck.AskAsync"/>.</exception>
    private async Task ConvertAsync(Group group, MergedSettings settings, ServiceCheck check, string[]? names = null)
    {
        settings.RefuseAgain(group.Merged);
        while (settings.Pending.FirstOrDefault(item => names is null || names.Contains(item.Name)) is { } conversion && check.Process is not null)
        {
            var result = await check.AskAsync(process => ConvertAsync(check.Loaded, process, group.Schema, conversion, CancellationToken.None));
            group.Converted.Add(conversion, result);
            settings.Refresh();
            settings.RefuseAgain(group.Merged);
        }
    }

    /// <summary>Completes what counts now for a group. Clients see all results together, with one new view. Before that, they see nothing of it, also when another request has done a part.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="group">The group.</param>
    /// <param name="convert">Does the conversions of the values that it gets, as far as there is a process.</param>
    private async Task CompleteAsync(Loaded loaded, Group group, Func<MergedSettings, Task> convert)
    {
        MergedSettings current = group.Merged;
        if (current.Pending.Count == 0) return;
        var complete = new MergedSettings(current);
        await convert(complete);
        if (complete.Pending.Count == 0 && group.Merged == current && ReferenceEquals(FindLoaded(loaded.Holder), loaded)) Use(group, complete);
    }

    /// <summary>Replaces all that this machine sets.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="group">The group.</param>
    /// <param name="overrides">The new values. A password has the number that it has now, or one of <paramref name="added"/>.</param>
    /// <param name="check">Asks the process that runs.</param>
    /// <param name="added">The new passwords.</param>
    /// <exception cref="JsonRpcException">See <see cref="ServiceCheck.AskAsync"/>.</exception>
    private async Task<Candidate> CreateCandidateAsync(Loaded loaded, Group group, JsonObject overrides, ServiceCheck check, IReadOnlyDictionary<int, NewSecret>? added = null)
    {
        Holder holder = loaded.Holder;
        added ??= s_noSecrets;

        // No other number can come from System.
        if (SettingsStore.GetNumbers(overrides).Except(SettingsStore.GetNumbers(group.Overrides)).Except(added.Keys).Any()) return CreateRefusal(group, [new SettingProblem(string.Empty, NoNumbers)]);

        // The file can have changed since the service has started. Then the client has not seen what counts, and the new view tells it.
        await CompleteAsync(loaded, group, settings => ConvertAsync(group, settings, check));
        MergedSettings before = group.Merged;
        MergedSettings after = await MergeAgainAsync(overrides, upTo: SettingsLayers.CommandLine);
        var problems = new List<SettingProblem>(FindNew(after, before));

        // A change that makes it smaller helps, also when it is still too large.
        if (after.Size > before.Size
            && MessageSize(loaded.Groups.Select(other => other == group ? after : other.Merged)) > SettingsChecker.MaxBytes)
            problems.Add(new SettingProblem(string.Empty, $"With this change, the settings of {holder.Id} would not fit into the {SettingsChecker.MaxBytes} bytes that a service can get at its start."));
        else if (GetSize(CreateState(loaded, group, overrides, after)) is var size and > MaxStateBytes && size > GetSize(CreateState(loaded, group, group.Overrides, before)))
            problems.Add(new SettingProblem(string.Empty, $"With this change, the settings would not fit into the {MaxStateBytes} bytes that an answer can have."));

        // A reset in rescue mode is for the next normal boot. No machine overrides count now.
        string[] hidden = [];
        MergedSettings? later = null;
        string[] names = Mode == SettingsMode.Rescue ? [] : [.. SettingsLayers.FindChanged(group.Schema, group.Overrides, overrides).Where(target => after.FindNames(SettingsLayers.CommandLine, [target[0]]) is not null)
            .Select(target => group.Schema.Root.Find(target[0])?.ReplacedBy ?? target[0]).Distinct()];
        if (names.Length > 0)
        {
            // Only these settings need their conversions now. Another one that hangs must not stand in the way.
            MergedSettings unmasked = await MergeAgainAsync(overrides, upTo: SettingsLayers.Machine, names);
            MergedSettings earlier = await MergeAgainAsync(group.Overrides, upTo: SettingsLayers.Machine, names);

            // What a weaker source has counts only for a converted dictionary that this compares.
            JsonObject convertedBefore = earlier.GetConverted(SettingsLayers.Machine), convertedNow = unmasked.GetConverted(SettingsLayers.Machine);
            string[] dictionaries = [.. convertedBefore.Concat(convertedNow).Select(static item => item.Key).Intersect(names)];
            JsonObject below = dictionaries.Length == 0 ? [] : (await MergeAgainAsync(overrides, upTo: SettingsLayers.Image, dictionaries)).Values;

            // The first change of a converted dictionary writes all of its entries, and an undo takes them away again. So this compares the entries, whichever of the two names the file has.
            hidden = [.. SettingsLayers.FindChanged(group.Schema, WriteConverted(group.Overrides, earlier, convertedBefore), WriteConverted(overrides, unmasked, convertedNow))
                .Select(target => after.FindNames(SettingsLayers.CommandLine, target)).OfType<string>().Distinct().Take(SettingProblems.MaxCount)];
            if (hidden.Length > 0)
            {
                await ConvertAsync(group, unmasked, check);
                await ConvertAsync(group, earlier, check);
                later = unmasked;
            }

            // An old value that the service cannot convert has no entries to compare. The command line would hide this too, until a start without it.
            problems.AddRange(FindNew(unmasked, earlier).Except(problems));

            JsonObject WriteConverted(JsonObject values, MergedSettings merged, JsonObject converted) =>
                SettingsLayers.WriteConverted(group.Schema, values, converted, below, name => merged.Pending.Any(conversion => conversion.Name == name));
        }
        return new Candidate(overrides, after, Bound(problems))
        {
            Hidden = hidden.Length == 0 ? null : $"The kernel command line of this start sets {string.Join(" and ", hidden)}, so the change counts only after a start without it.",
            Later = later,
            NewSecrets = added,
        };

        async Task<MergedSettings> MergeAgainAsync(JsonObject values, string upTo, string[]? names = null)
        {
            MergedSettings merged = Merge(holder, group, values, upTo, group.Secrets.With(added));
            await ConvertAsync(group, merged, check, names);
            return merged;
        }

        // What was wrong before is not a mistake of this change.
        static IEnumerable<SettingProblem> FindNew(MergedSettings now, MergedSettings before) => now.LeftOut.Except(before.LeftOut).Select(static item => new SettingProblem(item.Path, item.Text));
    }

    /// <summary>Lets the process that runs check the values of a candidate. The answer can be anything.</summary>
    /// <returns>What is wrong with the values.</returns>
    /// <exception cref="JsonRpcException">See <see cref="ServiceCheck.AskAsync"/>.</exception>
    private async Task<SettingProblem[]> CheckInServiceAsync(Candidate candidate, ServiceCheck check)
    {
        foreach (MergedSettings settings in candidate.Later is { } later ? (MergedSettings[])[candidate.Merged, later] : [candidate.Merged])
        {
            // Nobody sets anything, and the service knows its defaults.
            if (settings.IsDefault) continue;
            SettingProblem[] problems = ReadAnswer(settings.Schema, await check.AskAsync(process => AskAsync(check.Loaded.Holder, process, settings)));
            if (problems.Length > 0) return problems;
        }
        return [];
    }

    private async Task<SettingProblem[]> AskAsync(Holder holder, IMelodyProcess process, MergedSettings settings)
    {
        SettingProblem[] problems;
        try
        {
            problems = await process.CheckSettingsAsync(settings.Schema.Name, settings.PublicValues, CancellationToken.None);
        }
        catch (JsonRpcException exception) when (exception.Code is not (JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Unavailable))
        {
            problems = [new SettingProblem(string.Empty, exception.Code == JsonRpcErrorCodes.NotFound ? "The program has no such settings." : "The service could not check these values.")];
        }

        // The process works, also when the client does not wait any more.
        _manager.TrustConversion(holder.Id, process);
        return problems;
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

    /// <summary>
    /// What one request of a client needs from the process that runs. The questions of one request come one after the other, with one time limit for all of them, and no other request asks the same service meanwhile.
    /// </summary>
    /// <param name="manager">The settings.</param>
    /// <param name="loaded">The settings and the owner of the service that received the request.</param>
    /// <param name="waits">Whether to wait for the end of another request, instead of a refusal.</param>
    /// <param name="throwIfOld">Throws when the request does not count any more: another view, another owner, or a missing permission or proposal.</param>
    private sealed class ServiceCheck(SettingsManager manager, Loaded loaded, bool waits, Action throwIfOld) : IDisposable
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private IMelodyProcess? _process;
        private CancellationTokenSource? _isOver;
        private Task _answer = Task.CompletedTask;
        private long _since;

        private Holder Holder => Loaded.Holder;

        /// <summary>Gets the settings of the service version and owner that received the request.</summary>
        internal Loaded Loaded { get; } = loaded;

        /// <summary>Gets the process, or <see langword="null"/> when there is none that is ready. All questions go to the first one.</summary>
        internal IMelodyProcess? Process => _process ??= Holder.Process;

        /// <summary>Asks the process for something. The answer can come after the end of the time, and then nobody gets it.</summary>
        /// <param name="ask">Sends the question.</param>
        /// <exception cref="JsonRpcException">Another request asks the service (<see cref="SettingsErrorCodes.Busy"/>), or there is no process, no answer in time or none any more (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
        internal async Task<T> AskAsync<T>(Func<IMelodyProcess, Task<T>> ask)
        {
            if (Process is not { } process) throw CreateEnded();
            try
            {
                if (_isOver is null) await BeginAsync(process);
                VerifyProcess(process);
                Task<T> answer = ask(process);
                _answer = answer;
                T result = await answer.WaitAsync(_isOver!.Token);
                VerifyProcess(process);
                return result;
            }
            catch (Exception exception) when (exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
            {
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{Holder.Id} has not checked the values within {CheckTimeout.TotalSeconds:0} seconds.");
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
            {
                throw CreateEnded();
            }
        }

        private async Task BeginAsync(IMelodyProcess process)
        {
            _since = manager._time.GetTimestamp();
            _isOver = new CancellationTokenSource(CheckTimeout, manager._time);
            while (manager._checks.TryGetValue(Holder.Id, out (IMelodyProcess Process, Task Done) other) && other.Process == process)
            {
                if (!waits) throw new JsonRpcException(SettingsErrorCodes.Busy, $"{Holder.Id} still checks other values. Try again.");
                await other.Done.WaitAsync(_isOver.Token);
                VerifyProcess(process);
            }
            manager._checks[Holder.Id] = (process, _done.Task);
        }

        private void VerifyProcess(IMelodyProcess process)
        {
            // A completed task can win WaitAsync even when the time is already over.
            if (manager._time.GetElapsedTime(_since) >= CheckTimeout) throw new OperationCanceledException(_isOver!.Token);
            if (manager._manager.IsStopping || Holder.Process != process) throw CreateEnded();
            throwIfOld();
        }

        private JsonRpcException CreateEnded() => new(JsonRpcErrorCodes.WrongState, $"{Holder.Id} has ended while it checked the values.");

        public void Dispose()
        {
            if (_isOver is null) return;
            _isOver.Dispose();
            _ = ReleaseAsync();
        }

        /// <summary>Lets the next request ask. Not before the process has answered: otherwise each new request would add one to those that it still has to do.</summary>
        private async Task ReleaseAsync()
        {
            await _answer.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            if (manager._checks.TryGetValue(Holder.Id, out (IMelodyProcess Process, Task Done) own) && own.Done == _done.Task) manager._checks.Remove(Holder.Id);
            _done.SetResult();
        }
    }
}
