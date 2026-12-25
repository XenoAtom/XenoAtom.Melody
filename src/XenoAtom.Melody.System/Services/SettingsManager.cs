// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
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

    /// <summary>How many processes of a version can hang or end during a conversion. After that, no process gets old values any more, so the service starts before the manager gives it up.</summary>
    internal const int MaxLostProcesses = 3;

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
    /// <param name="machine">Uses the settings of the machine itself, or <see langword="null"/> in a test without them.</param>
    internal SettingsManager(ServiceManager manager, ChangeGate gate, Func<string, SettingsOwner> findOwner, IEnumerable<BootSetting> commandLine, SettingsStore store, string earlierPath, TimeProvider time, MachineService? machine = null)
    {
        _manager = manager;
        _gate = gate;
        _findOwner = findOwner;
        _commandLine = [.. commandLine];
        _store = store;
        _earlierPath = earlierPath;
        _time = time;
        _system = machine is null ? null : new SystemHolder(this, machine);
        foreach (BootSetting setting in _commandLine.Where(setting => FindHolder(setting.Group) is null).DistinctBy(static setting => (setting.Group, GetFirstName(setting.Path))))
            Log.Warn($"The kernel parameter 'melody.set={setting.Group}:{GetFirstName(setting.Path)}' has no effect. {DescribeUnknown(setting.Group)}");

        // Another plan, or another owner after the end of a deployment.
        manager.Changed += WithdrawOperations;
        manager.Changed += OnChanged;
        gate.Opened += OnChanged;
    }

    /// <summary>
    /// Gets the settings for a process whose service has not started yet. The process converts old settings and checks all values first. What it cannot convert and what it refuses is left out, so that the
    /// value of the source below counts, and at the end the default. It stays in the file, and <see cref="WatchAsync"/> tells what is wrong.
    /// </summary>
    /// <param name="service">The service.</param>
    /// <param name="process">Its process.</param>
    /// <returns>The values of each group as a JSON object, by the name of the group.</returns>
    /// <exception cref="TimeoutException">The process has not checked the values in time.</exception>
    /// <exception cref="JsonRpcException">The process cannot check them.</exception>
    internal Task<Dictionary<string, string>> GetForStartAsync(ServiceEntry service, IMelodyProcess process) => GetForStartAsync(GetHolder(service), process);

    private async Task<Dictionary<string, string>> GetForStartAsync(Holder holder, IMelodyProcess process)
    {
        Loaded loaded = await LoadAsync(holder);
        VerifyStart(loaded, process);

        // This also finds a password that the disk could not give at an earlier start.
        MergedSettings[] before = GetCurrent();
        Dictionary<string, Dictionary<int, string>> texts = await ReadSecretsAsync(loaded, renews: true);
        VerifyStart(loaded, process);
        MergedSettings[] all = MergeAll();
        if (Array.Exists(all, static settings => settings.NeedsCheck))
        {
            await WaitUntilItAnswersAsync(loaded, process);
            long since = _time.GetTimestamp();
            using var isOver = new CancellationTokenSource(CheckTimeout, _time);
            try
            {
                while (true)
                {
                    // A group can lose something to another one that needs more space, and has to be checked again then.
                    while (Array.Find(all, static settings => settings.NeedsCheck) is { } settings) await CheckAsync(loaded, settings, all, process, since, isOver.Token);
                    MergedSettings[] now = GetCurrent();
                    if (before.AsSpan().SequenceEqual(now)) break;

                    // Meanwhile, somebody has saved the same values from another source, or the file has changed.
                    before = now;
                    texts = await ReadSecretsAsync(loaded, renews: true);
                    VerifyStart(loaded, process);
                    all = MergeAll();
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
            {
                throw CreateCheckTimeout();
            }
        }
        for (int i = 0; i < all.Length; i++)
        {
            Report(all[i]);
            Use(loaded.Groups[i], all[i]);
            loaded.Groups[i].Given = (process, all[i]);
        }
        return Reveal(loaded, all, texts);

        MergedSettings[] GetCurrent() => Array.ConvertAll(loaded.Groups, static group => group.Merged);

        MergedSettings[] MergeAll()
        {
            MergedSettings[] merged = Array.ConvertAll(loaded.Groups, group => Merge(holder, group));
            FitIntoMessage(merged);
            return merged;
        }
    }

    /// <summary>
    /// Finds out why a service cannot start with the diagnostics of .NET. It would get no password, see <see cref="Reveal"/>, and a service that works without its password can do harm: the one of the network could cut the
    /// connection of the PC that asks. So a person decides whether it goes on without one.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <returns>The reason and what to do, for a person, or <see langword="null"/>.</returns>
    internal async Task<string?> FindDiagnosticsProblemAsync(string service)
    {
        if (_manager.Plan.Find(service) is not { } entry) return null;
        Holder holder = GetHolder(entry);
        if (holder.FindSecretsProblem() is not null || !Array.Exists(holder.Schemas, static schema => SettingsSchema.HasSecret(schema.Root))) return null;
        Loaded loaded = await LoadAsync(holder);

        // Also one that is lost: its file can be there again at the next start.
        return Array.Find(loaded.Groups, static group => SettingsLayers.FindSecrets(group.Schema, group.Overrides).Count > 0) is not { } group ? null
            : $"{DescribeDiagnostics(service)} Deploy a version from the PC to look into it, which gets no password, or set the passwords of {group.Schema.Name} to null before.";
    }

    private static string DescribeDiagnostics(string service) => $"The memory of {service} would have a password of this machine, and whoever uses the diagnostics of .NET can read it.";

    /// <summary>Refuses a request with a password when the service that brings it has diagnostics: the text is in its memory too. A PC asks for this before it sends one, so this is for other clients.</summary>
    /// <exception cref="JsonRpcException">It has them (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private void ThrowIfObserved(string service)
    {
        if (_manager.HasDiagnostics(service))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState,
                $"The diagnostics of {service} are open, so others can read its memory, and with it a password that goes through it. 'melody services restart {service}' closes them. Use another password then.");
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

    /// <summary>Gets what this machine has saved for itself and for the services of its image. <c>melody setup</c> takes it along to another disk, see <see cref="SettingsTransfer"/>.</summary>
    /// <param name="image">The plan of the image, without packages. A package can have other groups than the service that it replaces, so this reads the files of the image.</param>
    /// <returns>The files for the new disk, or <see langword="null"/> when this machine has set nothing.</returns>
    /// <exception cref="InvalidDataException">A group cannot be read or would not fit on the new disk, or a password is lost.</exception>
    internal async Task<TransferredSettings?> ExportAsync(BootPlan image)
    {
        if (Mode == SettingsMode.InMemory) return null;
        await _files.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                EarlierSettings earlier = _earlier ?? EarlierSettings.Load(_earlierPath);
                var groups = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
                var secrets = new Dictionary<string, Dictionary<int, NewSecret>>(StringComparer.Ordinal);
                foreach ((string service, SettingsSchema schema) in SettingsTransfer.GetGroups(image))
                {
                    var group = new Group(schema, _store.Load(service, schema.Name, ServiceRule.ImageSigner), earlier.Read(schema));
                    if (group.Stored.HasAnotherOwner) continue;
                    if (group.Stored.Problem is { } problem) throw new InvalidDataException($"The settings of {schema.Name} cannot be taken along. {problem} Change or reset them first.");
                    if (group.Overrides.Count == 0) continue;
                    if (SettingsTransfer.FindSizeProblem(service, schema.Name, group.Overrides) is { } tooLarge)
                        throw new InvalidDataException($"{tooLarge} Reset some of them first.");
                    groups.Add(schema.Name, group.Overrides);
                    if (ReadNewSecrets(image, service, group) is { Count: > 0 } own) secrets.Add(schema.Name, own);
                }
                return groups.Count == 0 ? null : TransferredSettings.Create(groups, secrets);
            });
        }
        finally
        {
            _files.Release();
        }
    }

    /// <summary>Reads the passwords of a group of the image that another disk has to get: all that the file of the group names, also those that this image does not know.</summary>
    /// <exception cref="InvalidDataException">One is lost, or does not fit the settings of the image any more. Without it, the service on the other disk could not work, and nobody would know why.</exception>
    private Dictionary<int, NewSecret> ReadNewSecrets(BootPlan image, string service, Group group)
    {
        var secrets = new Dictionary<int, NewSecret>();
        HashSet<int> numbers = SettingsStore.GetNumbers(group.Overrides);
        if (SettingsLayers.FindSecrets(group.Schema, group.Overrides).Exists(static place => place.Number == 0))
            throw Lost("The file with the settings has no valid number for it.");
        if (numbers.Count == 0) return secrets;
        var texts = new Dictionary<int, string>();
        StoredSecrets stored = _store.LoadSecrets(service, group.Schema.Name, ServiceRule.ImageSigner, texts);

        // An older image can have no declaration for a password that the other system still needs.
        foreach (int number in numbers)
        {
            if (stored.Find(number) is not { } secret) throw Lost(stored.Problem ?? "System does not have it any more.");
            secrets.Add(number, new NewSecret(secret.Path, secret.BelongsTo, texts[number]));
        }

        // Check the installed image, even during a deployment or in rescue mode. The new disk needs the saved values to work both with and without the kernel parameters.
        JsonElement defaults = image.Find(service)?.Settings.GetValueOrDefault(group.Schema.Name) ?? default;
        SettingsLayer[] layers = ReadLayers(group.Schema, defaults, group.Overrides, []);
        JsonObject current = SettingsLayers.Merge(group.Schema, layers);
        foreach (SecretPlace place in SettingsLayers.FindSecrets(group.Schema, SettingsLayers.Merge(group.Schema, layers[..2])))
        {
            if (stored.FindProblem(place) is not null || (!place.IsInEntry && stored.FindProblem(place with { Record = current }) is not null))
                throw Lost("The password no longer matches the settings it was saved for.");
        }
        return secrets;

        InvalidDataException Lost(string reason) => new($"A password of {group.Schema.Name} cannot be taken along. {reason} 'melody settings get {group.Schema.Name}' shows which one is lost. Set it again, or set it to null.");
    }

    /// <summary>Reads the files of a service, unless this has happened before.</summary>
    private async Task<Loaded> LoadAsync(Holder holder)
    {
        if (FindLoaded(holder) is { } loaded) return loaded;
        await _files.WaitAsync();
        try
        {
            return await LoadUnderLockAsync(holder);
        }
        finally
        {
            _files.Release();
        }
    }

    private async Task<Loaded> LoadUnderLockAsync(Holder holder)
    {
        if (FindLoaded(holder) is { } known) return known;
        SettingsOwner owner = holder.Owner;
        string? signer = Mode == SettingsMode.InMemory ? null : owner.Signer;
        SettingsSchema[] schemas = holder.Schemas;
        bool knowsEarlier = _earlier is not null;
        Group[] groups = signer is null ? Array.ConvertAll(schemas, static schema => new Group(schema, new StoredSettings(null, null), []))
            : await Task.Run(() =>
            {
                _earlier ??= EarlierSettings.Load(_earlierPath);
                return Array.ConvertAll(schemas, schema => new Group(schema, _store.Load(holder.Id, schema.Name, signer), signer == ServiceRule.ImageSigner ? _earlier.Read(schema) : [])
                {
                    Secrets = LoadSecrets(holder, schema, signer, collects: true),
                });
            });

        foreach (Group group in groups)
        {
            if (group.Stored.Problem is { } problem) Log.Warn($"The settings of this machine for {group.Schema.Name}: {problem}");
            if (group.Secrets.Problem is { } lost) Log.Warn($"The passwords of this machine for {group.Schema.Name}: {lost}");
            group.Merged = Merge(holder, group);

            // This machine cannot use the newer name before somebody changes the setting. The other sources are written by hand.
            foreach ((SettingMember old, string source) in group.Merged.Old.Where(static item => item.Source != SettingsLayers.Machine))
                Log.Warn($"'{old.Name}' of {group.Schema.Name}, which {Describe(source)} sets, is an old setting. Use '{old.ReplacedBy}' there instead.");
            Renew(group);
        }

        // Until somebody has set something with this version.
        if (signer is not null && Array.TrueForAll(groups, static group => group.Stored.Current is null)) ReportLost(holder.Id);

        // Nobody asks for the settings of a service that has none any more.
        if (!knowsEarlier && _earlier is not null)
        {
            foreach (ServiceEntry other in _manager.Plan.Services.Where(static other => other.Manifest.Settings.Count == 0)) ReportLost(other.Id);
        }
        return _loaded[holder.Id] = new Loaded(holder, owner, groups);
    }

    /// <summary>Tells which values of an earlier version of Melody do not count, without the values.</summary>
    private void ReportLost(string service)
    {
        foreach ((string name, string? replacement) in _earlier!.FindLost(service)) Log.Warn($"An earlier version of Melody has set '{name}' of {service} on this machine. It does not count any more. {replacement}".TrimEnd());
    }

    private Loaded? FindLoaded(Holder holder) =>
        _loaded.GetValueOrDefault(holder.Id) is { } loaded && ReferenceEquals(loaded.Holder, holder) && loaded.Owner == holder.Owner ? loaded : null;

    private JsonRpcException NotFound(string group) => new(JsonRpcErrorCodes.NotFound, DescribeUnknown(group));

    /// <summary>Tells that no service has a group, and which ones the service with this id has.</summary>
    private string DescribeUnknown(string group)
    {
        string[] others = _manager.Plan.Find(group) is { } service ? [.. service.Manifest.Settings.Keys] : [];
        return $"No service of this machine has the settings '{group}'.{(others.Length > 0 ? $" {group} has: {string.Join(", ", others)}." : string.Empty)}";
    }

    /// <summary>Reads which passwords the disk has for a group. Not on the loop, and only one call at a time.</summary>
    /// <param name="holder">Who has the group.</param>
    /// <param name="schema">The group.</param>
    /// <param name="signer">To whom the values belong.</param>
    /// <param name="collects">Whether to delete what an interrupted save has left.</param>
    /// <param name="texts">Gets the texts, by their numbers, or is <see langword="null"/>.</param>
    private StoredSecrets LoadSecrets(Holder holder, SettingsSchema schema, string signer, bool collects, Dictionary<int, string>? texts = null)
    {
        if (!SettingsSchema.HasSecret(schema.Root)) return StoredSecrets.Empty;
        if (collects && Mode == SettingsMode.Normal) _store.CollectSecrets(holder.Id, schema.Name);
        return _store.LoadSecrets(holder.Id, schema.Name, signer, texts);
    }

    /// <summary>Reads the texts of all passwords of a service, for a process that starts.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="renews">Whether what the disk has now also counts for clients. A trial changes nothing for them.</param>
    /// <returns>The texts of each group that has some, by their numbers.</returns>
    private async Task<Dictionary<string, Dictionary<int, string>>> ReadSecretsAsync(Loaded loaded, bool renews)
    {
        var texts = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);

        // System itself gets here with the lock when it reads its own settings again. It has no password.
        Group[] groups = Mode == SettingsMode.InMemory || loaded.Owner.Signer is null ? [] : Array.FindAll(loaded.Groups, static group => SettingsSchema.HasSecret(group.Schema.Root));
        if (groups.Length == 0) return texts;
        await _files.WaitAsync();
        try
        {
            foreach (Group group in groups)
            {
                var own = new Dictionary<int, string>();
                StoredSecrets secrets = await Task.Run(() => LoadSecrets(loaded.Holder, group.Schema, loaded.Owner.Signer!, collects: false, own));
                texts.Add(group.Schema.Name, own);
                if (renews) group.Secrets = secrets;
            }
        }
        finally
        {
            _files.Release();
        }
        return texts;
    }

    /// <summary>Writes the values as a service gets them in the message that starts it. This is the only place where the texts of its passwords go out of System.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="all">The values of its groups.</param>
    /// <param name="texts">The texts of each group, see <see cref="ReadSecretsAsync"/>.</param>
    /// <exception cref="JsonRpcException">The service may not have them any more, its process has the diagnostics of .NET, or one is missing (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private Dictionary<string, string> Reveal(Loaded loaded, MergedSettings[] all, Dictionary<string, Dictionary<int, string>> texts) =>
        all.ToDictionary(static settings => settings.Schema.Name, settings =>
        {
            if (!settings.Secrets.Any()) return settings.Values.ToJsonString();
            if (loaded.Holder.FindSecretsProblem() is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, problem);

            // Whatever has opened them. This start fails, and the next one is a normal one.
            if (_manager.HasDiagnostics(loaded.Holder.Id)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeDiagnostics(loaded.Holder.Id));
            return SettingsLayers.RevealSecrets(settings.Schema, settings.Values, number => texts.GetValueOrDefault(settings.Schema.Name)?.GetValueOrDefault(number)
                ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The disk does not have a password of {settings.Schema.Name} any more.")).ToJsonString();
        });

    private MergedSettings Merge(Holder holder, Group group) => Merge(holder, group, group.Overrides);

    /// <summary>Merges the values of a group, without what its schema refuses. Whoever needs the values of a group gets them from here.</summary>
    /// <param name="holder">Who has the group.</param>
    /// <param name="group">The group.</param>
    /// <param name="overrides">What this machine sets.</param>
    /// <param name="upTo">The strongest source that counts.</param>
    /// <param name="secrets">The passwords that System has, or <see langword="null"/> for those of the disk.</param>
    private MergedSettings Merge(Holder holder, Group group, JsonObject overrides, string upTo = SettingsLayers.CommandLine, StoredSecrets? secrets = null)
    {
        var leftOut = new List<LeftOutSetting>();
        SettingsLayer[] layers = ReadLayers(holder, group, overrides, leftOut);
        layers = layers[..(Array.FindIndex(layers, layer => layer.Source == upTo) + 1)];
        secrets ??= group.Secrets;
        bool hasPasswords = SettingsSchema.HasSecret(group.Schema.Root);
        return new MergedSettings(group.Schema, layers, leftOut.Where(item => Array.Exists(layers, layer => layer.Source == item.Source)), group.Converted,
            hasPasswords && holder.FindSecretsProblem() is { } reason ? secrets.Withhold(reason) : secrets, hasPasswords && upTo != SettingsLayers.Image ? FindExpected() : []);

        // When it is not certain what this machine has saved, a password that System has can be one that the lost version had.
        IEnumerable<string> FindExpected() => group.Schema.Root.Members.Where(member => member.Type.Shape == SettingShape.Secret
            && (overrides[member.Name] is not null || (group.Stored.Problem is not null && overrides == group.Overrides && secrets.HasPath(SettingPath.Append(string.Empty, member.Name))))).Select(static member => member.Name);
    }

    private SettingsLayer[] ReadLayers(Holder holder, Group group, JsonObject overrides, List<LeftOutSetting> leftOut)
    {
        // A deployment without an installed version has no owner. A kernel parameter for an absent service stays unused.
        if (holder.Owner.Signer is null) return [];
        return ReadLayers(group.Schema, holder.GetImageValues(group.Schema.Name), Mode == SettingsMode.Normal ? overrides : null, leftOut);
    }

    private SettingsLayer[] ReadLayers(SettingsSchema schema, JsonElement image, JsonObject? overrides, List<LeftOutSetting> leftOut)
    {
        BootSetting[] commandLine = [.. _commandLine.Where(setting => setting.Group == schema.Name)];
        return
        [
            Read(SettingsLayers.Image, problems => image.ValueKind == JsonValueKind.Undefined ? [] : SettingsChecker.Read(schema, image, isLayer: true, problems),
                name => image.ValueKind == JsonValueKind.Object && image.TryGetProperty(name, out _)),
            Read(SettingsLayers.Machine, problems => overrides is null ? [] : SettingsChecker.Read(schema, SettingsLayers.ToElement(overrides), isLayer: true, problems), name => overrides?.ContainsKey(name) == true),
            Read(SettingsLayers.CommandLine, problems => SettingsLayers.Assemble(schema, commandLine.Select(static setting => (setting.Path, setting.Text)), problems),
                name => Array.Exists(commandLine, setting => SettingPath.Parse(setting.Path)?[0] == name)),
        ];

        SettingsLayer Read(string source, Func<List<SettingProblem>, JsonObject> read, Func<string, bool> isNamed)
        {
            var problems = new List<SettingProblem>();
            JsonObject values = read(problems);

            // A damaged file can have any number of them, and a client gets all.
            leftOut.AddRange(problems.Take(SettingProblems.MaxCount).Select(problem => new LeftOutSetting(problem.Path, problem.Text, source, IsFromService: false)));
            return new SettingsLayer(source, values) { Ignored = SettingsLayers.RemoveIgnored(schema, values, isNamed) };
        }
    }

    private static int MessageSize(IEnumerable<MergedSettings> groups) =>
        SettingsChecker.GetMessageSize(groups.Select(static settings => (settings.Schema.Name, settings.Values.ToJsonString()))) + groups.Sum(static settings => settings.SecretsSize);

    /// <summary>All groups of a service travel in one message. What comes from a conversion gives way first, because the old values did fit. Then the largest group does, until the rest fits.</summary>
    private static void FitIntoMessage(MergedSettings[] all)
    {
        string reason = $"All settings of the service together have more than the {SettingsChecker.MaxBytes} bytes that it can get at its start.";
        while (MessageSize(all) > SettingsChecker.MaxBytes)
        {
            MergedSettings converted = all.MaxBy(static settings => settings.ConvertedSize)!;
            if (converted.ConvertedSize > 0) converted.LeaveOutConverted(reason);
            else all.MaxBy(static settings => settings.IsDefault ? 0 : settings.Size)!.UseDefaults(reason);
        }
    }

    private void VerifyStart(Loaded loaded, IMelodyProcess process)
    {
        if (!loaded.Holder.IsStarting(process)) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{loaded.Holder.Id} has stopped while checking its settings.");
        if (!ReferenceEquals(FindLoaded(loaded.Holder), loaded)) throw new JsonRpcException(SettingsErrorCodes.OldRevision, $"{loaded.Holder.Id} belongs to another owner now, and so do its settings.");
    }

    /// <summary>The time for checks begins with the first answer. A process that is not ready in time is stopped by the manager.</summary>
    private async Task WaitUntilItAnswersAsync(Loaded loaded, IMelodyProcess process)
    {
        try
        {
            await process.PingAsync(CancellationToken.None);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.DeadlineExceeded)
        {
            VerifyStart(loaded, process);
            await process.PingAsync(CancellationToken.None);
        }
        VerifyStart(loaded, process);
    }

    /// <summary>Asks a process that starts for something. All its questions together have <see cref="CheckTimeout"/>.</summary>
    private async Task<T> AskAtStartAsync<T>(Loaded loaded, IMelodyProcess process, Func<Task<T>> ask, long since, CancellationToken isOver)
    {
        VerifyStart(loaded, process);
        if (_time.GetElapsedTime(since) >= CheckTimeout) throw CreateCheckTimeout();
        T answer = await ask().WaitAsync(isOver);
        VerifyStart(loaded, process);
        if (_time.GetElapsedTime(since) >= CheckTimeout) throw CreateCheckTimeout();
        return answer;
    }

    private Task<SettingProblem[]?> CheckAtStartAsync(Loaded loaded, MergedSettings settings, IMelodyProcess process, long since, CancellationToken isOver) =>
        AskAtStartAsync(loaded, process, async () =>
        {
            try
            {
                return (SettingProblem[]?)await process.CheckSettingsAsync(settings.Schema.Name, settings.PublicValues, isOver);
            }
            catch (JsonRpcException exception)
            {
                // A failed start goes to the log. The message of the process can repeat a value or a key.
                throw new JsonRpcException(exception.Code, exception.Code == JsonRpcErrorCodes.NotFound ? "The program has no such settings." : "The process could not check its settings.");
            }
        }, since, isOver);

    private async Task CheckAsync(Loaded loaded, MergedSettings settings, MergedSettings[] all, IMelodyProcess process, long since, CancellationToken isOver)
    {
        for (int i = 0; i < MaxChecks && settings.NeedsCheck; i++)
        {
            // What is left out, or does not fit, can make the old value of the source below count.
            while (Array.Exists(all, static other => other.Pending.Count > 0))
            {
                foreach (MergedSettings other in all) await ConvertAtStartAsync(loaded, other, process, isTrial: false, since, isOver);

                // The new values can be larger.
                FitIntoMessage(all);
            }
            if (settings.IsDefault) return;

            SettingProblem?[]? problems = await CheckAtStartAsync(loaded, settings, process, since, isOver);
            if (problems is { Length: 0 })
            {
                settings.Accept();
                return;
            }
            settings.Refuse(problems ?? []);

            // The values of the source below can be larger.
            FitIntoMessage(all);
        }
        if (settings.NeedsCheck) settings.UseDefaults("The service refuses these values too.");
    }

    /// <summary>Lets a process that starts convert the old settings of a group. What it cannot convert does not count, and then the source below can need a conversion.</summary>
    /// <param name="loaded">The service.</param>
    /// <param name="settings">The values of the group.</param>
    /// <param name="process">The process.</param>
    /// <param name="isTrial">Whether it tries a change. When it hangs or ends, the change is undone, and that says nothing about the next start.</param>
    /// <param name="since">When the first question was asked.</param>
    /// <param name="isOver">Tells when the time is over.</param>
    /// <exception cref="TimeoutException">The process hangs. Its next one does not get the same old values any more, and starts without them.</exception>
    /// <exception cref="JsonRpcException">The process has ended. The same counts when it did so by itself.</exception>
    private async Task ConvertAtStartAsync(Loaded loaded, MergedSettings settings, IMelodyProcess process, bool isTrial, long since, CancellationToken isOver)
    {
        ConvertedSettings results = loaded.Find(settings.Schema.Name).Converted;
        while (settings.Pending is [var conversion, ..])
        {
            try
            {
                var result = await AskAtStartAsync(loaded, process, () => ConvertAsync(loaded, process, settings.Schema, conversion, isOver, isTrial), since, isOver);
                results.Add(conversion, result);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException or JsonRpcException { Code: JsonRpcErrorCodes.DeadlineExceeded })
            {
                if (!isTrial) LoseConversion(loaded, process, settings.Schema, conversion, DescribeHang(conversion));
                throw CreateCheckTimeout();
            }
            settings.Refresh();
        }
    }

    /// <summary>Asks for a conversion. Only the caller knows whether the answer is still in time and from the right process.</summary>
    /// <exception cref="JsonRpcException">The process hangs, or it has ended.</exception>
    private async Task<(JsonNode? Value, string? Problem)> ConvertAsync(Loaded loaded, IMelodyProcess process, SettingsSchema schema, SettingConversion conversion, CancellationToken cancellationToken, bool isTrial = false)
    {
        // Another request can have finished while this one waited for the process.
        if (loaded.Find(schema.Name).Converted.TryGet(conversion, out JsonNode? value, out string? problem)) return (value, problem);
        if (loaded.LostProcesses >= MaxLostProcesses) return (null, $"The service has hung or ended {MaxLostProcesses} times while it converted other settings, so it did not get this one.");

        // A trial goes back to the saved settings. At a normal start or during a preview, the next process must not retry a conversion that ended this one.
        if (!isTrial) _manager.WatchConversion(loaded.Holder.Id, process, () => LoseConversion(loaded, process, schema, conversion, $"The service has ended while it converted this to '{conversion.Name}'."));
        bool isConnected = true;
        try
        {
            string answer = await process.ReplaceSettingsAsync(schema.Name, conversion.Values, cancellationToken);
            problem = SettingsLayers.ReadConverted(schema, conversion.Name, answer, out value);
            return (value, problem);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
        {
            // Only the end of the process tells whether it is lost, and it can come before or after this.
            isConnected = false;
            if (!isTrial) _manager.DoubtConversion(loaded.Holder.Id, process);
            throw;
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.DeadlineExceeded)
        {
            // Also for a client that has not waited until now. The process can go on, so this alone does not lose it.
            if (!isTrial && IsWanted(loaded, process)) loaded.Find(schema.Name).Converted.Fail(conversion, DescribeHang(conversion));
            throw;
        }
        catch (JsonRpcException exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A program that was built with an older SDK does not have the method.
            return (null, exception.Code is JsonRpcErrorCodes.MethodNotFound or JsonRpcErrorCodes.NotFound ? $"The program has no conversion to '{conversion.Name}'."
                : $"The service could not convert this to '{conversion.Name}'. Its log can have more.");
        }
        finally
        {
            if (!isTrial && isConnected) _manager.WatchConversion(loaded.Holder.Id, process, null);
        }
    }

    /// <summary>Gets whether what a process does, or does not do, says something about the next one.</summary>
    private bool IsWanted(Loaded loaded, IMelodyProcess process) => loaded.Holder.IsWanted(process) && ReferenceEquals(FindLoaded(loaded.Holder), loaded);

    private static string DescribeHang(SettingConversion conversion) => $"The service has not converted this to '{conversion.Name}' within {CheckTimeout.TotalSeconds:0} seconds.";

    /// <summary>A process has hung at its start or has ended, and nobody has asked for that. The next one does not get the same old values.</summary>
    private void LoseConversion(Loaded loaded, IMelodyProcess process, SettingsSchema schema, SettingConversion conversion, string problem)
    {
        if (!IsWanted(loaded, process)) return;
        loaded.Find(schema.Name).Converted.Fail(conversion, problem);

        // A process that hangs is ended after that.
        if (loaded.LastLost == process) return;
        loaded.LastLost = process;
        loaded.LostProcesses++;
        Log.Warn($"{loaded.Holder.Id} did not convert the old settings {conversion.Old} of {schema.Name}. It starts again without them.");
    }

    private static TimeoutException CreateCheckTimeout() => new($"It has not checked its settings within {CheckTimeout.TotalSeconds:0} seconds.");

    /// <summary>Writes into the log what does not count. It has no value, no key of an entry, and no text of the service.</summary>
    private static void Report(MergedSettings settings)
    {
        foreach (LeftOutSetting item in settings.LeftOut.DistinctBy(static item => (item.Source, GetFirstName(item.Path), item.IsFromService)))
        {
            string name = GetFirstName(item.Path);
            string subject = name.Length == 0 ? settings.Schema.Name : $"{(item.Conversion?.Name == name ? item.Conversion.Old : $"'{name}'")} of {settings.Schema.Name}";
            Log.Warn($"What {Describe(item.Source)} sets for {subject} does not count. {(item.IsFromService ? "The service refuses it." : item.Text)}");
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

    /// <summary>The settings of a service or of System, as long as the plan has the same version of it.</summary>
    private sealed record Loaded(Holder Holder, SettingsOwner Owner, Group[] Groups)
    {
        /// <summary>Gets or sets how many processes have hung or ended while they converted old settings.</summary>
        internal int LostProcesses { get; set; }

        /// <summary>Gets or sets the last one of them.</summary>
        internal IMelodyProcess? LastLost { get; set; }

        internal Group Find(string name) => Array.Find(Groups, group => group.Schema.Name == name)!;
    }

    /// <param name="schema">What the group has.</param>
    /// <param name="stored">What the disk has.</param>
    /// <param name="earlier">What an earlier version of Melody has saved.</param>
    private sealed class Group(SettingsSchema schema, StoredSettings stored, JsonObject earlier)
    {
        internal SettingsSchema Schema => schema;

        /// <summary>Gets what the service has converted from old settings.</summary>
        internal ConvertedSettings Converted { get; } = new();

        /// <summary>Gets or sets what the disk has.</summary>
        internal StoredSettings Stored { get; set; } = stored;

        /// <summary>Gets or sets which passwords the disk has. The texts are not in the memory.</summary>
        internal StoredSecrets Secrets { get; set; } = StoredSecrets.Empty;

        /// <summary>Gets or sets what counts since the last start of the service or the last change.</summary>
        internal MergedSettings Merged { get; set; } = null!;

        /// <summary>Gets or sets the last process that has got values, and which ones. It does not know what has changed on the disk since.</summary>
        internal (IMelodyProcess Process, MergedSettings Values)? Given { get; set; }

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
