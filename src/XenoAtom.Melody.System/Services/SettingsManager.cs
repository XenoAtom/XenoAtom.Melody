// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>To whom the settings of a service belong.</summary>
/// <param name="Signer">The image for one of its services, otherwise the source of the installed package, or <see langword="null"/> when no version is installed.</param>
/// <param name="IsTemporary">Whether a version runs that the PC has deployed, and that is gone after the next start of the machine.</param>
internal readonly record struct SettingsOwner(string? Signer, bool IsTemporary);

/// <summary>
/// The settings of the services: puts together the default of the service, the values of the image, of this machine and of the kernel command line, and saves those of this machine. It offers
/// <c>melody.settings</c>.
/// </summary>
/// <remarks>Everything runs on the loop of the <see cref="ServiceManager"/>, except the files.</remarks>
internal sealed partial class SettingsManager : ISettings
{
    /// <summary>The time for all checks of a process together.</summary>
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How often a process checks the values of a group: the first time, and three times after something was left out.</summary>
    internal const int MaxChecks = 4;

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ChangeGate _gate;
    private readonly Func<string, SettingsOwner> _findOwner;
    private readonly BootSetting[] _commandLine;
    private readonly SettingsStore _store;
    private readonly string _earlierPath;
    private readonly TimeProvider _time;

    // Only one call uses the files at a time.
    private readonly SemaphoreSlim _files = new(1);
    private readonly Dictionary<string, Loaded> _loaded = new(StringComparer.Ordinal);
    private EarlierSettings? _earlier;

    /// <summary>Gets or sets what tells why the settings of this machine must stay as they are now, or <see langword="null"/>. See <see cref="PackagesService.FindTrialAsync"/>.</summary>
    internal Func<Task<string?>> FindTrial { get; init; } = static () => Task.FromResult<string?>(null);

    /// <summary>Creates the object. It reads no file yet: the settings of a service are read before its first start. The log tells which kernel parameters are for no service.</summary>
    /// <param name="manager">Knows the services of the machine, with the values of the image, and their processes.</param>
    /// <param name="gate">Lets one change run at a time.</param>
    /// <param name="findOwner">Finds out to whom the settings of a service belong.</param>
    /// <param name="commandLine">The values of the kernel command line.</param>
    /// <param name="store">The files with the values of this machine.</param>
    /// <param name="earlierPath">The file with the values that an earlier version of Melody has saved, see <see cref="EarlierSettings"/>.</param>
    /// <param name="time">The clock.</param>
    internal SettingsManager(ServiceManager manager, ChangeGate gate, Func<string, SettingsOwner> findOwner, IEnumerable<BootSetting> commandLine, SettingsStore store, string earlierPath, TimeProvider time)
    {
        _manager = manager;
        _gate = gate;
        _findOwner = findOwner;
        _commandLine = [.. commandLine];
        _store = store;
        _earlierPath = earlierPath;
        _time = time;
        foreach (BootSetting setting in _commandLine.Where(setting => FindService(setting.Group) is null).DistinctBy(static setting => (setting.Group, GetFirstName(setting.Path))))
            Log.Warn($"The kernel parameter 'melody.set={setting.Group}:{GetFirstName(setting.Path)}' has no effect. {DescribeUnknown(setting.Group)}");

        // Another plan, or another owner after the end of a deployment.
        manager.Changed += OnChanged;
        gate.Opened += OnChanged;
    }

    /// <summary>
    /// Gets the settings for a process whose service has not started yet. The process checks them first. What it refuses is left out, so that the value of the source below counts, and at the end the
    /// default. It stays in the file, and <see cref="WatchAsync"/> tells what is wrong.
    /// </summary>
    /// <param name="service">The service.</param>
    /// <param name="process">Its process.</param>
    /// <returns>The values of each group as a JSON object, by the name of the group.</returns>
    /// <exception cref="TimeoutException">The process has not checked the values in time.</exception>
    /// <exception cref="JsonRpcException">The process cannot check them.</exception>
    internal async Task<Dictionary<string, string>> GetForStartAsync(ServiceEntry service, IMelodyProcess process)
    {
        Loaded loaded = await LoadAsync(service);
        ThrowIfStopped(service, process);
        MergedSettings[] before = Array.ConvertAll(loaded.Groups, static group => group.Merged);
        MergedSettings[] all = Array.ConvertAll(loaded.Groups, group => Merge(service, group));
        FitIntoMessage(all);
        if (Array.Exists(all, static settings => settings.Values.Count > 0))
        {
            await WaitUntilItAnswersAsync(service, process);
            long since = _time.GetTimestamp();
            using var isOver = new CancellationTokenSource(CheckTimeout, _time);
            try
            {
                foreach (MergedSettings settings in all) await CheckAsync(service, settings, all, process, since, isOver.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
            {
                throw CreateCheckTimeout();
            }
        }
        for (int i = 0; i < all.Length; i++)
        {
            Report(all[i]);

            // A change can have replaced them while the process has answered. Then the service starts again.
            if (loaded.Groups[i].Merged == before[i]) Use(loaded.Groups[i], all[i]);
        }
        return all.ToDictionary(static settings => settings.Schema.Name, static settings => settings.Values.ToJsonString());
    }

    /// <summary>Lists the settings of a group with the values that the service has, or gets at its next start.</summary>
    /// <param name="name">The name of the group.</param>
    /// <returns>The settings. There are none for the id of a service that has no settings at all.</returns>
    /// <exception cref="JsonRpcException">No service has the group (<see cref="JsonRpcErrorCodes.NotFound"/>).</exception>
    internal async Task<ServiceSetting[]> ListSettingsAsync(string name)
    {
        if (_manager.Plan.Find(name) is { Manifest.Settings.Count: 0 } && FindService(name) is null) return [];
        Loaded loaded = await LoadAsync(FindService(name) ?? throw NotFound(name));
        Group group = loaded.Find(name);
        Dictionary<string, string> problems = DescribeProblems(group.Uncertainty ?? group.Stored.Problem, group.Merged);
        var settings = new List<ServiceSetting>();
        foreach (LayeredValue value in group.Merged.List())
        {
            problems.Remove(value.Path, out string? problem);
            settings.Add(new ServiceSetting(value.Path, value.Value is null ? null : SettingText.Write(value.Value), value.Source, value.Description, problem));
        }

        // Something that is not there, such as an entry of which nothing counts.
        foreach ((string path, string problem) in problems.OrderBy(static item => item.Key, StringComparer.Ordinal))
            settings.Add(new ServiceSetting(path, null, group.Merged.LeftOut.FirstOrDefault(item => item.Path == path)?.Source ?? SettingsLayers.Machine, group.Schema.Description, problem));
        return [.. settings];
    }

    /// <summary>Changes what this machine sets, and saves it before it counts.</summary>
    /// <param name="name">The name of the group.</param>
    /// <param name="path">The path of the setting.</param>
    /// <param name="text">The value as a text, or <see langword="null"/> to go back to the one of the image or of the service.</param>
    /// <param name="author">Who changes it.</param>
    /// <param name="cancellationToken">Stops to wait for another change. The change itself cannot be cancelled.</param>
    /// <returns>The service that has to start again to get other values, or <see langword="null"/> when they stay, for example because the command line decides.</returns>
    /// <exception cref="JsonRpcException">The group or the setting does not exist (<see cref="JsonRpcErrorCodes.NotFound"/>), the setting cannot have the value (<see cref="JsonRpcErrorCodes.InvalidParams"/>), or it cannot be
    /// saved (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal async Task<string?> ChangeSettingAsync(string name, string path, string? text, SettingsAuthor author, CancellationToken cancellationToken)
    {
        if (Mode != SettingsMode.Normal) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        if (await FindTrial() is { } trial) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, trial);
        await _files.WaitAsync(cancellationToken);
        try
        {
            ServiceEntry service = FindService(name) ?? throw NotFound(name);
            SettingsOwner owner = _findOwner(service.Id);
            if (owner.IsTemporary || owner.Signer is not { } signer)
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeTemporary(service.Id));

            Loaded loaded = await LoadUnderLockAsync(service);

            // The file lock serializes changes to settings, not deployments or changes of the installed packages.
            if (!IsCurrent())
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The version of {service.Id} changed while System was reading its settings. Read them again before changing them.");

            Group group = loaded.Find(name);
            var problems = new List<SettingProblem>();
            if (SettingsLayers.CreateEdit(group.Schema, path, text, problems, out bool exists) is not { } edit)
                throw new JsonRpcException(exists ? JsonRpcErrorCodes.InvalidParams : JsonRpcErrorCodes.NotFound, Describe(name, problems));

            JsonObject stored = group.Overrides;
            JsonObject below = new MergedSettings(group.Schema, ReadLayers(service, group, stored, []).Where(static layer => layer.Source is SettingsLayers.Image), []).Values;
            if (SettingsLayers.Apply(group.Schema, stored, below, [edit], problems) is not { } changed) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, Describe(name, problems));
            JsonObject before = group.Merged.Values;
            MergedSettings after;
            SavedSettings saved;
            StoredSettings? reread = null;
            try
            {
                if (StoredSettings.SameValues(stored, changed))
                {
                    // A repeated request must not report success for a value that the file no longer has.
                    reread = await Task.Run(() => _store.Load(service.Id, name, signer), CancellationToken.None);
                    group.Stored.VerifyCurrent(reread.Current, reread.Problem);
                    ThrowIfRefused(name, edit.Path, service.Id);
                    return null;
                }

                after = Merge(service, group, changed);
                if (SettingsChecker.GetSizeInMessage(after.Values) > SettingsChecker.GetSizeInMessage(before)
                    && MessageSize(loaded.Groups.Select(other => other == group ? after : other.Merged)) > SettingsChecker.MaxBytes)
                    throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"With this value, the settings of {service.Id} would not fit into the {SettingsChecker.MaxBytes} bytes that a service can get at its start.");

                // A disk can need longer than the loop may stand still.
                saved = await Task.Run(() => _store.Save(service.Id, name, signer, changed, author, group.Earlier, group.Stored), CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
            {
                Log.Error(exception, $"The settings of this machine for {name} cannot be written.");

                // The disk can have either version now. Keep the results of Check for every group that did not change.
                reread ??= await Task.Run(() => _store.Load(service.Id, name, signer), CancellationToken.None);
                if (!group.Stored.Matches(reread.Current, reread.Problem))
                {
                    group.Stored = reread;
                    group.Merged = Merge(service, group);
                    Renew(group);
                }
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The setting was not saved: {exception.Message}");
            }
            group.Stored = new StoredSettings(saved.Revision, saved.Notice);
            group.Merged = after;
            Renew(group);

            // Without the value and without the key of an entry: whoever reads the log may not have the right to read the settings.
            string setting = SettingPath.Parse(edit.Path)![0];
            Log.Info(text is null ? $"{author.By} removes what this machine sets for '{setting}' of {name}." : $"{author.By} sets '{setting}' of {name}.");
            if (saved.Notice is { } notice) Log.Warn($"The settings of this machine for {name}: {notice}");
            // A replacement that started during the write gets its own settings. Do not restart it for its predecessor.
            return IsCurrent() && !JsonNode.DeepEquals(before, after.Values) ? service.Id : null;

            bool IsCurrent() => ReferenceEquals(service, FindService(name)) && _findOwner(service.Id) == owner;
        }
        finally
        {
            _files.Release();
        }
    }

    /// <summary>Reports a refusal to the caller, also when the same change is sent again.</summary>
    internal void ThrowIfRefused(string name, string path, string service)
    {
        if (FindRefusal(name, path) is { } refusal) throw new JsonRpcException(ServicesErrorCodes.StartFailed, $"The value is saved, but it does not count, because {service} refuses it: {refusal}");
    }

    /// <summary>Finds out why something that this machine sets does not count, although it was saved: the service refuses it. This is known after the start of the service.</summary>
    /// <param name="name">The name of the group.</param>
    /// <param name="path">The path of a setting.</param>
    /// <returns>What the service says, or <see langword="null"/>.</returns>
    internal string? FindRefusal(string name, string path)
    {
        if (FindService(name) is not { } service || FindLoaded(service) is not { } loaded || SettingPath.Parse(path) is not { } names) return null;
        Group group = loaded.Find(name);
        if (group.Schema.Root.Find(names[0]) is not { } member) return null;
        LeftOutSetting[] refused = [.. group.Merged.LeftOut.Where(item => item is { IsFromService: true, Source: SettingsLayers.Machine } && Affects(item.Path)).Take(SettingProblems.MaxCount)];
        return refused.Length == 0 ? null : string.Join(' ', refused.Select(static item => new SettingProblem(item.Path, item.Text).ToString()));

        // A refusal of a member rejects its whole entry, not every entry of the dictionary.
        bool Affects(string refusedPath)
        {
            if (refusedPath.Length == 0) return true;
            if (SettingPath.Parse(refusedPath) is not { } other || other[0] != names[0]) return false;
            return names.Length == 1 || other.Length == 1 || member.Type.Shape != SettingShape.Dictionary
                || SettingsChecker.NormalizeKey(member.Type, names[1]) == SettingsChecker.NormalizeKey(member.Type, other[1]);
        }
    }

    /// <summary>Deletes what this machine sets for a service that is gone, also the earlier versions.</summary>
    /// <param name="service">The id of the service.</param>
    /// <returns><see langword="false"/> if there was nothing.</returns>
    /// <exception cref="IOException">Something cannot be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be deleted.</exception>
    /// <exception cref="LinuxException">Something cannot be deleted.</exception>
    internal async Task<bool> DeleteAsync(string service)
    {
        await _files.WaitAsync();
        try
        {
            _loaded.Remove(service);
            return await Task.Run(() => _store.Delete(service));
        }
        finally
        {
            _files.Release();
        }
    }

    /// <summary>Reads the files of a service, unless this has happened before.</summary>
    private async Task<Loaded> LoadAsync(ServiceEntry service)
    {
        if (FindLoaded(service) is { } loaded) return loaded;
        await _files.WaitAsync();
        try
        {
            return await LoadUnderLockAsync(service);
        }
        finally
        {
            _files.Release();
        }
    }

    private async Task<Loaded> LoadUnderLockAsync(ServiceEntry service)
    {
        if (FindLoaded(service) is { } known) return known;
        SettingsOwner owner = _findOwner(service.Id);
        string? signer = Mode == SettingsMode.InMemory ? null : owner.Signer;
        SettingsSchema[] schemas = GetSchemas(service);
        bool knowsEarlier = _earlier is not null;
        Group[] groups = signer is null ? Array.ConvertAll(schemas, static schema => new Group(schema, new StoredSettings(null, null), []))
            : await Task.Run(() =>
            {
                _earlier ??= EarlierSettings.Load(_earlierPath);
                return Array.ConvertAll(schemas, schema => new Group(schema, _store.Load(service.Id, schema.Name, signer), signer == ServiceRule.ImageSigner ? _earlier.Read(schema) : []));
            });

        foreach (Group group in groups)
        {
            if (group.Stored.Problem is { } problem) Log.Warn($"The settings of this machine for {group.Schema.Name}: {problem}");
            group.Merged = Merge(service, group);
            Renew(group);
        }

        // Until somebody has set something with this version.
        if (signer is not null && Array.TrueForAll(groups, static group => group.Stored.Current is null)) ReportLost(service.Id);

        // Nobody asks for the settings of a service that has none any more.
        if (!knowsEarlier && _earlier is not null)
        {
            foreach (ServiceEntry other in _manager.Plan.Services.Where(static other => other.Manifest.Settings.Count == 0)) ReportLost(other.Id);
        }
        return _loaded[service.Id] = new Loaded(service, owner, groups);
    }

    /// <summary>Tells which values of an earlier version of Melody do not count, without the values.</summary>
    private void ReportLost(string service)
    {
        foreach ((string name, string? replacement) in _earlier!.FindLost(service)) Log.Warn($"An earlier version of Melody has set '{name}' of {service} on this machine. It does not count any more. {replacement}".TrimEnd());
    }

    private Loaded? FindLoaded(ServiceEntry service) =>
        _loaded.GetValueOrDefault(service.Id) is { } loaded && ReferenceEquals(loaded.Service, service) && loaded.Owner == _findOwner(service.Id) ? loaded : null;

    private ServiceEntry? FindService(string group) => Array.Find(_manager.Plan.Services, service => service.Manifest.Settings.ContainsKey(group));

    private JsonRpcException NotFound(string group) => new(JsonRpcErrorCodes.NotFound, DescribeUnknown(group));

    /// <summary>Tells that no service has a group, and which ones the service with this id has.</summary>
    private string DescribeUnknown(string group)
    {
        string[] others = _manager.Plan.Find(group) is { } service ? [.. service.Manifest.Settings.Keys] : [];
        return $"No service of this machine has the settings '{group}'.{(others.Length > 0 ? $" {group} has: {string.Join(", ", others)}." : string.Empty)}";
    }

    private MergedSettings Merge(ServiceEntry service, Group group) => Merge(service, group, group.Overrides);

    /// <summary>Merges the values of a group, without what its schema refuses. Whoever needs the values of a group gets them from here.</summary>
    private MergedSettings Merge(ServiceEntry service, Group group, JsonObject overrides, bool hasCommandLine = true)
    {
        var leftOut = new List<LeftOutSetting>();
        IEnumerable<SettingsLayer> layers = ReadLayers(service, group, overrides, leftOut);
        if (hasCommandLine) return new MergedSettings(group.Schema, layers, leftOut);
        return new MergedSettings(group.Schema, layers.Where(static layer => layer.Source != SettingsLayers.CommandLine), leftOut.Where(static item => item.Source != SettingsLayers.CommandLine));
    }

    private SettingsLayer[] ReadLayers(ServiceEntry service, Group group, JsonObject overrides, List<LeftOutSetting> leftOut)
    {
        // A deployment without an installed version has no owner. A kernel parameter for an absent service stays unused.
        if (_findOwner(service.Id).Signer is null) return [];
        SettingsSchema schema = group.Schema;
        return
        [
            Read(SettingsLayers.Image, problems => service.Settings.TryGetValue(schema.Name, out var values) ? SettingsChecker.Read(schema, values, isLayer: true, problems) : []),
            Read(SettingsLayers.Machine, problems => Mode == SettingsMode.Normal ? SettingsChecker.Read(schema, SettingsLayers.ToElement(overrides), isLayer: true, problems) : []),
            Read(SettingsLayers.CommandLine, problems => SettingsLayers.Assemble(schema, _commandLine.Where(setting => setting.Group == schema.Name).Select(static setting => (setting.Path, setting.Text)), problems)),
        ];

        SettingsLayer Read(string source, Func<List<SettingProblem>, JsonObject> read)
        {
            var problems = new List<SettingProblem>();
            JsonObject values = read(problems);

            // A damaged file can have any number of them, and a client gets all.
            leftOut.AddRange(problems.Take(SettingProblems.MaxCount).Select(problem => new LeftOutSetting(problem.Path, problem.Text, source, IsFromService: false)));
            return new SettingsLayer(source, values);
        }
    }

    private static int MessageSize(IEnumerable<MergedSettings> groups) =>
        SettingsChecker.GetMessageSize(groups.Select(static settings => (settings.Schema.Name, settings.Values.ToJsonString())));

    /// <summary>All groups of a service travel in one message. The largest one gives way, until the rest fits.</summary>
    private static void FitIntoMessage(MergedSettings[] all)
    {
        while (MessageSize(all) > SettingsChecker.MaxBytes)
            all.MaxBy(static settings => SettingsChecker.GetSizeInMessage(settings.Values))!.UseDefaults($"All settings of the service together have more than the {SettingsChecker.MaxBytes} bytes that it can get at its start.");
    }

    private void ThrowIfStopped(ServiceEntry service, IMelodyProcess process)
    {
        if (!_manager.IsStarting(service, process)) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{service.Id} has stopped while checking its settings.");
    }

    /// <summary>The time for checks begins with the first answer. A process that is not ready in time is stopped by the manager.</summary>
    private async Task WaitUntilItAnswersAsync(ServiceEntry service, IMelodyProcess process)
    {
        try
        {
            await process.PingAsync(CancellationToken.None);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.DeadlineExceeded)
        {
            ThrowIfStopped(service, process);
            await process.PingAsync(CancellationToken.None);
        }
        ThrowIfStopped(service, process);
    }

    private async Task<SettingProblem[]?> AskAtStartAsync(ServiceEntry service, MergedSettings settings, IMelodyProcess process, long since, CancellationToken isOver)
    {
        ThrowIfStopped(service, process);
        if (_time.GetElapsedTime(since) >= CheckTimeout) throw CreateCheckTimeout();
        SettingProblem[]? problems = await process.CheckSettingsAsync(settings.Schema.Name, settings.Values.ToJsonString(), isOver).WaitAsync(isOver);
        ThrowIfStopped(service, process);
        if (_time.GetElapsedTime(since) >= CheckTimeout) throw CreateCheckTimeout();
        return problems;
    }

    private async Task CheckAsync(ServiceEntry service, MergedSettings settings, MergedSettings[] all, IMelodyProcess process, long since, CancellationToken isOver)
    {
        // Nobody sets anything, and the service knows its defaults.
        for (int i = 0; i < MaxChecks && settings.Values.Count > 0; i++)
        {
            SettingProblem?[]? problems;
            try
            {
                problems = await AskAtStartAsync(service, settings, process, since, isOver);
            }
            catch (JsonRpcException exception)
            {
                throw CreateCheckFailure(exception);
            }
            if (problems is { Length: 0 }) return;
            settings.Refuse(problems ?? []);

            // The values of the source below can be larger.
            FitIntoMessage(all);
        }
        if (settings.Values.Count > 0) settings.UseDefaults("The service refuses these values too.");
    }

    private static TimeoutException CreateCheckTimeout() => new($"It has not checked its settings within {CheckTimeout.TotalSeconds:0} seconds.");

    // A failed start goes to the log. The message of the process can repeat a value or a key.
    private static JsonRpcException CreateCheckFailure(JsonRpcException exception) =>
        new(exception.Code, exception.Code == JsonRpcErrorCodes.NotFound ? "The program has no such settings." : "The process could not check its settings.");

    /// <summary>Writes into the log what does not count. It has no value, no key of an entry, and no text of the service.</summary>
    private static void Report(MergedSettings settings)
    {
        foreach (LeftOutSetting item in settings.LeftOut.DistinctBy(static item => (item.Source, GetFirstName(item.Path), item.IsFromService)))
        {
            string name = GetFirstName(item.Path);
            Log.Warn($"What {Describe(item.Source)} sets for {(name.Length == 0 ? settings.Schema.Name : $"'{name}' of {settings.Schema.Name}")} does not count. {(item.IsFromService ? "The service refuses it." : item.Text)}");
        }
    }

    /// <summary>Gets what the log can have of a path. The rest can be the key of an entry.</summary>
    private static string GetFirstName(string path) => path.Split('/')[0];

    private static string Describe(string source) => source switch
    {
        SettingsLayers.Image => "the image",
        SettingsLayers.CommandLine => "the kernel command line",
        _ => "this machine",
    };

    private static string Describe(string group, List<SettingProblem> problems) =>
        $"{group}: {string.Join(' ', problems.Take(SettingProblems.MaxCount).Select(static problem => problem with { Text = SettingProblems.Shorten(problem.Text, SettingProblems.MaxTextLength) }))}";

    /// <summary>The settings of a service, as long as the plan has the same version of it.</summary>
    private sealed record Loaded(ServiceEntry Service, SettingsOwner Owner, Group[] Groups)
    {
        internal Group Find(string name) => Array.Find(Groups, group => group.Schema.Name == name)!;
    }

    /// <param name="schema">What the group has.</param>
    /// <param name="stored">What the disk has.</param>
    /// <param name="earlier">What an earlier version of Melody has saved.</param>
    private sealed class Group(SettingsSchema schema, StoredSettings stored, JsonObject earlier)
    {
        internal SettingsSchema Schema => schema;

        /// <summary>Gets or sets what the disk has.</summary>
        internal StoredSettings Stored { get; set; } = stored;

        /// <summary>Gets or sets what counts since the last start of the service or the last change.</summary>
        internal MergedSettings Merged { get; set; } = null!;

        /// <summary>Gets or sets the name of this state, see <see cref="SettingsState.View"/>.</summary>
        internal string View { get; set; } = null!;

        /// <summary>Gets or sets why the version on disk is unknown. The last readable state stays intact, including values from settings.json.</summary>
        internal string? Uncertainty { get; set; }

        /// <summary>Gets what an earlier version of Melody has saved. It counts until the group has a file, also a damaged one.</summary>
        internal JsonObject Earlier => earlier;

        /// <summary>Gets what this machine sets, as it is stored.</summary>
        internal JsonObject Overrides => Stored.Current?.Values ?? (Stored.Problem is null ? Earlier : []);
    }
}
