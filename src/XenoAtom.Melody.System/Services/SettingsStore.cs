// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What the disk has for a group.</summary>
/// <param name="Current">The version that counts, or <see langword="null"/> when this machine has set nothing.</param>
/// <param name="Problem">What is wrong with the file, or <see langword="null"/>. It never has a value of a setting.</param>
internal sealed record StoredSettings(StoredRevision? Current, string? Problem)
{
    /// <summary>Gets whether the file is readable but belongs to someone else. The installer leaves it behind.</summary>
    internal bool HasAnotherOwner { get; init; }

    // JsonNode.DeepEquals treats 3.0 and 3 as equal, but only the second spelling fits an integer setting.
    internal static bool SameValues(JsonObject? first, JsonObject? second) => first?.ToJsonString() == second?.ToJsonString();

    // With no readable revision, only an absent file without a problem allows values from settings.json.
    internal bool Matches(StoredRevision? current, string? problem) =>
        Current?.Revision == current?.Revision && SameValues(Current?.Values, current?.Values) && (current is not null || (Problem is null) == (problem is null));

    internal void VerifyCurrent(StoredRevision? current, string? problem)
    {
        if (!Matches(current, problem))
            throw new InvalidDataException("The file has changed since System read it. Read the settings again before changing them.");
    }
}

/// <summary>A version that was saved.</summary>
/// <param name="Revision">The new version.</param>
/// <param name="Notice">Why it is not certain that a power cut leaves this version on the disk, or <see langword="null"/>.</param>
internal sealed record SavedSettings(StoredRevision Revision, string? Notice);

/// <summary>Who changes a group.</summary>
/// <param name="By">The service that asks System, such as <c>melody.devlink</c>.</param>
/// <param name="For">For whom it asks, such as the name of a PC, or <see langword="null"/>.</param>
/// <param name="Reason">The reason in the words of who asks, or <see langword="null"/>.</param>
/// <param name="AllowedBy">Who has allowed it for a person, or <see langword="null"/> when nobody was asked.</param>
internal sealed record SettingsAuthor(string By, string? For = null, string? Reason = null, string? AllowedBy = null);

/// <summary>The steps of <see cref="SettingsStore.Save"/>, so that a test can let each of them fail.</summary>
internal enum SettingsSaveStep
{
    /// <summary>Before the folders are created.</summary>
    Folders,

    /// <summary>Before new passwords are written.</summary>
    Secrets,

    /// <summary>Before the old version gets its place among the earlier ones.</summary>
    Archive,

    /// <summary>Before the new version replaces the old one.</summary>
    Write,

    /// <summary>After the new version has its name, and before the disk has confirmed that.</summary>
    Written,

    /// <summary>Before the disk is asked again.</summary>
    Flush,

    /// <summary>Before the passwords are deleted that the new version does not need.</summary>
    Forget,

    /// <summary>Before the oldest versions are deleted.</summary>
    Prune,
}

/// <summary>
/// The files with what this machine sets. Each group has a file of its own, so a damaged one costs one group only, and the last ten versions before it. Its passwords have another file, in a folder beside
/// this one. Only System uses them, and no service sees them.
/// </summary>
/// <param name="root">The folder for all groups, <see cref="Folder"/>. The passwords are beside it, in <see cref="SecretsFolder"/>. The folder of its parent has to be there.</param>
/// <param name="time">Gives the time of a version.</param>
/// <param name="onStep">Is called at each step of <see cref="Save"/>. It is for tests.</param>
/// <remarks>
/// <para>The group <c>melody.network</c> is in <c>melody.network/main.json</c>, and <c>melody.network.wifi</c> in <c>melody.network/wifi.json</c>. The version 12 of the first one goes to
/// <c>melody.network/earlier/main.12.json</c>, with the same bytes.</para>
/// <para>Both copies of the system use these files. So a value that the schema does not know stays in them, and a file with a newer format is never replaced.</para>
/// <para>Nothing of it runs on the loop of the manager, and only one call runs at a time.</para>
/// </remarks>
internal sealed partial class SettingsStore(string root, TimeProvider time, Action<SettingsSaveStep>? onStep = null)
{
    /// <summary>The folder on a machine. A new format gets another folder.</summary>
    internal const string Folder = "/melody/state/settings";

    /// <summary>How many earlier versions of a group stay.</summary>
    internal const int MaxEarlier = 10;

    /// <summary>How many of them can be from the service itself. Otherwise a service that often changes its own settings would push out what a person has set.</summary>
    internal const int MaxOwnEarlier = MaxEarlier / 2;

    /// <summary>The most bytes of a file.</summary>
    internal const int MaxLength = SettingsChecker.MaxBytes;

    private const string EarlierFolder = "earlier";
    private const string DeletingPrefix = ".deleting-";

    private static readonly Logger Log = LogManager.GetLogger("services");

    // The groups whose last version has its name, while the disk did not confirm it.
    private readonly HashSet<string> _uncertain = new(StringComparer.Ordinal);

    /// <summary>Reads what this machine sets for a group. A damaged file is only a problem in the result, because the machine has to start.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="owner">Who vouches for the service, see <see cref="ServiceRule.Signer"/>. What another owner has saved under the same name does not count.</param>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    internal StoredSettings Load(string service, string group, string owner)
    {
        string name = GetFileName(service, group);
        try
        {
            if (!Directory.Exists(Path.Combine(root, service))) return new StoredSettings(null, null);
            using var all = new SecureDirectory(root);
            using SecureDirectory folder = all.OpenDirectory(service);
            Found found = Read(folder, name, service, group, owner);
            return new StoredSettings(found.Current, found.Problem) { HasAnotherOwner = found is { State: FileState.Good, Current: null } };
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            return new StoredSettings(null, $"The settings of this machine cannot be read, so they do not count: {exception.Message}");
        }
    }

    /// <summary>
    /// Gets whether anything was ever saved for a group, by any owner, even when nobody can read it any more. This does not prove that the file is on disk. See <see cref="ConfirmImport"/>.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    /// <exception cref="IOException">The files cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The files cannot be read.</exception>
    /// <exception cref="LinuxException">The files cannot be read.</exception>
    internal bool HasSaved(string service, string group)
    {
        string name = GetFileName(service, group);
        if (!Directory.Exists(Path.Combine(root, service))) return false;
        using var all = new SecureDirectory(root);
        using SecureDirectory folder = all.OpenDirectory(service);
        if (File.Exists(Path.Combine(folder.AccessPath, name + ".json"))) return true;
        if (!Directory.Exists(Path.Combine(folder.AccessPath, EarlierFolder))) return false;

        // The version 0 is there before the first one, so a power cut can leave it alone.
        using SecureDirectory earlier = folder.OpenDirectory(EarlierFolder);
        return FindEarlier(earlier, name).Any(static version => version.Number > 0);
    }

    /// <summary>Confirms the files and all their parent directories before System erases the transfer. A previous System can have stopped after creating any of them but before the disk confirmed it.</summary>
    internal void ConfirmImport()
    {
        using var disk = new SecureDirectory(Path.GetDirectoryName(Path.GetDirectoryName(root)!)!);
        onStep?.Invoke(SettingsSaveStep.Flush);
        disk.FlushFileSystem();
    }

    /// <summary>Reads the version that counts and the earlier ones that can still be used.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="owner">Who vouches for the service, see <see cref="ServiceRule.Signer"/>.</param>
    /// <returns>The versions, the latest one first. There are none when nothing was ever saved, or when no version can be used.</returns>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    /// <exception cref="IOException">The files cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The files cannot be read.</exception>
    /// <exception cref="LinuxException">The files cannot be read.</exception>
    internal StoredRevision[] LoadHistory(string service, string group, string owner)
    {
        string name = GetFileName(service, group);
        if (!Directory.Exists(Path.Combine(root, service))) return [];
        using var all = new SecureDirectory(root);
        using SecureDirectory folder = all.OpenDirectory(service);
        if (Read(folder, name, service, group, owner).Current is not { } current) return [];
        if (!Directory.Exists(Path.Combine(folder.AccessPath, EarlierFolder))) return [current];

        // A save that has failed can have left a copy of the version that counts.
        using SecureDirectory earlier = folder.OpenDirectory(EarlierFolder);
        IEnumerable<(int Number, string File)> versions = FindEarlier(earlier, name).Where(version => version.Number < current.Revision).OrderByDescending(static version => version.Number);
        return [current, .. versions.Select(version => TryReadEarlier(earlier, version, service, group, owner)).OfType<StoredRevision>().Take(MaxEarlier)];
    }

    /// <summary>
    /// Saves a new version of what this machine sets for a group. First the old version goes to the earlier ones, then the new one replaces it. After a power cut, the file has one of both.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="owner">Who vouches for the service, see <see cref="ServiceRule.Signer"/>.</param>
    /// <param name="values">All that this machine sets.</param>
    /// <param name="author">Who changes it.</param>
    /// <param name="initial">What this machine has set before its first version. It becomes the version 0.</param>
    /// <param name="expected">What the manager read before it applied the edit. A full replacement needs no earlier values.</param>
    /// <param name="secrets">The passwords that <paramref name="values"/> name for the first time, by their numbers.</param>
    /// <returns>The new version, which has replaced the old one.</returns>
    /// <exception cref="ArgumentException">The group cannot belong to the service.</exception>
    /// <exception cref="InvalidDataException">The new version is too large, or the file has a newer format. The old version stays.</exception>
    /// <exception cref="IOException">The new version cannot be written. The old version stays, unless the message says that this is not known.</exception>
    /// <exception cref="UnauthorizedAccessException">The new version cannot be written. The old version stays.</exception>
    /// <exception cref="LinuxException">The new version cannot be written. The old version stays.</exception>
    internal SavedSettings Save(string service, string group, string owner, JsonObject values, SettingsAuthor author, JsonObject initial, StoredSettings? expected = null, IReadOnlyDictionary<int, NewSecret>? secrets = null)
    {
        string name = GetFileName(service, group);
        onStep?.Invoke(SettingsSaveStep.Folders);
        string state = Path.GetDirectoryName(root)!;
        using var top = new SecureDirectory(Path.GetDirectoryName(state)!);
        using SecureDirectory states = top.CreateDirectory(Path.GetFileName(state));
        using SecureDirectory all = states.CreateDirectory(Path.GetFileName(root), isPrivate: true);
        using SecureDirectory folder = all.CreateDirectory(service, isPrivate: true);
        using SecureDirectory earlier = folder.CreateDirectory(EarlierFolder, isPrivate: true);
        if (_uncertain.Contains(group))
        {
            Flush(folder);
            _uncertain.Remove(group);
        }

        Found found = Read(folder, name, service, group, owner);
        if (found.State == FileState.Newer) throw new InvalidDataException($"{found.Problem} So this version of Melody cannot change them.");
        expected?.VerifyCurrent(found.Current, found.Problem);
        int highest = FindEarlier(earlier, name).Select(static version => version.Number).Append(found.FileRevision).Max();
        if (highest >= StoredRevision.MaxRevision) throw new InvalidDataException("The next revision would have a number that System cannot read.");
        StoredRevision revision = Create(service, group, owner, values, author, highest + 1, time.GetUtcNow());
        byte[] content = revision.ToJson();
        if (DescribeSize(group, content) is { } tooLarge) throw new InvalidDataException(tooLarge);
        HashSet<int> numbers = GetNumbers(values);
        if (secrets is not null && numbers.Count > 0)
        {
            HashSet<int> named = GetNumbers(found.Content is { } old ? StoredRevision.Parse(old, service, group).Values : found.Current?.Values);
            // An installation also gives numbers to lost passwords. Reserve them even when none of the texts arrived.
            if (secrets.Count > 0 || !numbers.IsSubsetOf(named)) AddSecrets(states, service, group, name, owner, named, secrets, numbers.Max());
        }

        onStep?.Invoke(SettingsSaveStep.Archive);
        string file = name + ".json";
        switch (found.State)
        {
            case FileState.Good:
                // A save that has failed after this step has left the same file.
                string archived = string.Create(CultureInfo.InvariantCulture, $"{name}.{found.FileRevision}.json");
                if (!HasContent(earlier, archived, found.Content!)) earlier.WriteAtomically(archived, found.Content, isPrivate: true);
                break;
            case FileState.Damaged:
                // A power cut from here on leaves no file. Then the latest earlier version counts, as it does now.
                File.Move(Path.Combine(folder.AccessPath, file), Path.Combine(earlier.AccessPath, string.Create(CultureInfo.InvariantCulture, $"{name}.{revision.Revision}.bad")), overwrite: true);
                earlier.Flush();
                folder.Flush();
                break;
            case FileState.Missing when highest == 0:
                earlier.WriteAtomically($"{name}.0.json", (revision with { Revision = 0, By = SystemContracts.Provider, For = null, Reason = null, AllowedBy = null, Values = initial }).ToJson(), isPrivate: true);
                break;
        }

        string? notice = Write(folder, group, file, content);
        if (notice is null) ForgetSecrets(service, group, name, numbers);
        Prune(folder, earlier, name, service, group, owner);
        return new SavedSettings(revision, notice);
    }

    /// <summary>Tells why a version would be too large for its file, before anybody tries its values.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="owner">Who vouches for the service.</param>
    /// <param name="values">All that this machine would set.</param>
    /// <param name="author">Who would change it.</param>
    /// <param name="revision">The revision to write, or the largest possible number if it is not known yet.</param>
    /// <returns>The reason, or <see langword="null"/> when it fits.</returns>
    internal static string? FindSizeProblem(string service, string group, string owner, JsonObject values, SettingsAuthor author, int revision = StoredRevision.MaxRevision) =>
        DescribeSize(group, Create(service, group, owner, values, author, revision, DateTimeOffset.MaxValue).ToJson());

    private static string? DescribeSize(string group, byte[] content) =>
        content.Length <= MaxLength ? null : $"The settings of this machine for {group} would have {content.Length} bytes, and at most {MaxLength} are possible.";

    private static StoredRevision Create(string service, string group, string owner, JsonObject values, SettingsAuthor author, int number, DateTimeOffset time) => new()
    {
        Revision = number,
        Time = time,
        By = author.By,
        For = author.For,
        Reason = author.Reason,
        AllowedBy = author.AllowedBy,
        Service = service,
        Group = group,
        Owner = owner,
        Values = values,
    };

    /// <summary>Deletes all groups of a service, with their earlier versions.</summary>
    /// <param name="service">The id of the service.</param>
    /// <returns><see langword="false"/> if there were none.</returns>
    /// <exception cref="ArgumentException">This is not the id of a service.</exception>
    /// <exception cref="IOException">Something cannot be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">Something cannot be deleted.</exception>
    /// <exception cref="LinuxException">Something cannot be deleted.</exception>
    internal bool Delete(string service)
    {
        if (!ServiceName.IsValid(service)) throw new ArgumentException($"'{service}' is not the id of a service.", nameof(service));

        // The passwords first. After a power cut, a group without them says that they are lost, and nobody would look for passwords without a group.
        Delete(Path.Combine(State, SecretsFolder), service);
        bool exists = Delete(root, service);
        if (exists) _uncertain.RemoveWhere(group => SettingsGroupName.FindWord(service, group) is not null);
        return exists;
    }

    private static bool Delete(string folder, string service)
    {
        if (!Directory.Exists(folder)) return false;
        using var all = new SecureDirectory(folder);

        // Away from its name first, so that a new service with this id never finds half of it.
        string path = Path.Combine(all.AccessPath, service);
        bool exists = Directory.Exists(path);
        if (exists)
        {
            Directory.Move(path, Path.Combine(all.AccessPath, $"{DeletingPrefix}{service}-{Guid.NewGuid():N}"));
            all.Flush();
        }

        // Also what a power cut has left of an earlier time.
        foreach (string deleting in Directory.GetDirectories(all.AccessPath, DeletingPrefix + "*")) Directory.Delete(deleting, recursive: true);
        return exists;
    }

    /// <returns>Why a power cut can bring the old version back, or <see langword="null"/>.</returns>
    private string? Write(SecureDirectory folder, string group, string file, byte[] content)
    {
        try
        {
            onStep?.Invoke(SettingsSaveStep.Write);
            folder.WriteAtomically(file, content, isPrivate: true);
            onStep?.Invoke(SettingsSaveStep.Written);
            return null;
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            bool isWritten;
            try
            {
                isWritten = HasContent(folder, file, content);
            }
            catch (Exception other) when (IsFailure(other))
            {
                // Nobody knows which version is there. The next change asks the disk again before it does anything.
                _uncertain.Add(group);
                throw new IOException($"{exception.Message} The file cannot be read either, so it is not known which version it has.", exception);
            }
            if (!isWritten) throw;

            // The new version has its name, so it counts from now on. Whether it is also on the disk is another question.
            try
            {
                Flush(folder);
                return null;
            }
            catch (Exception other) when (IsFailure(other))
            {
                Log.Error(other, $"The disk does not confirm the settings of this machine for {group}.");
                _uncertain.Add(group);
                return $"The disk does not confirm the new version, so a power cut can bring the old one back: {other.Message}";
            }
        }
    }

    private void Flush(SecureDirectory folder)
    {
        onStep?.Invoke(SettingsSaveStep.Flush);
        folder.Flush();
    }

    /// <summary>Deletes the oldest versions, and what a power cut has left. The new version is saved, so a failure is only a message in the log.</summary>
    private void Prune(SecureDirectory folder, SecureDirectory earlier, string name, string service, string group, string owner)
    {
        try
        {
            onStep?.Invoke(SettingsSaveStep.Prune);
            (int Number, string File)[] versions = [.. FindEarlier(earlier, name)];
            int[] numbers = [.. versions.Select(static version => version.Number).Distinct().OrderDescending()];
            if (numbers.Length > MaxOwnEarlier)
            {
                IEnumerable<int> own = versions.Select(version => TryReadEarlier(earlier, version, service, group, owner)).OfType<StoredRevision>().Where(version => version.By == service && version.For is null).Select(static version => version.Revision);
                // Apply the two limits separately. Even an otherwise empty history keeps only five from the service.
                HashSet<int> deleted = own.OrderDescending().Skip(MaxOwnEarlier).ToHashSet();
                deleted.UnionWith(numbers.Where(number => !deleted.Contains(number)).Skip(MaxEarlier));
                foreach ((int number, string file) in versions)
                {
                    if (deleted.Contains(number)) File.Delete(Path.Combine(earlier.AccessPath, file));
                }
            }
            foreach (SecureDirectory directory in (SecureDirectory[])[folder, earlier])
            {
                foreach (string left in Directory.GetFiles(directory.AccessPath, $".{name}.*")) File.Delete(left);
            }
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            Log.Warn(exception, $"Old versions of the settings in {folder.PathName} cannot be deleted.");
        }
    }

    private enum FileState
    {
        /// <summary>There is no file.</summary>
        Missing,

        /// <summary>The file can be used, perhaps by another owner only.</summary>
        Good,

        /// <summary>The file cannot be used, so an earlier version counts.</summary>
        Damaged,

        /// <summary>A newer version of Melody has written the file, so an earlier version counts, and nothing replaces the file.</summary>
        Newer,
    }

    /// <param name="State">Whether the file can be used.</param>
    /// <param name="Current">The version that counts.</param>
    /// <param name="Content">The bytes of a good file.</param>
    /// <param name="FileRevision">The number in a good file.</param>
    /// <param name="Problem">What is wrong.</param>
    private sealed record Found(FileState State, StoredRevision? Current, byte[]? Content, int FileRevision, string? Problem);

    private static Found Read(SecureDirectory folder, string name, string service, string group, string owner)
    {
        string file = name + ".json";
        var state = FileState.Missing;
        string problem = "The file with the settings of this machine is gone.";
        if (File.Exists(Path.Combine(folder.AccessPath, file)))
        {
            try
            {
                byte[] content = ReadFile(folder, file);
                StoredRevision revision = StoredRevision.Parse(content, service, group);
                return revision.Owner == owner
                    ? new Found(FileState.Good, revision, content, revision.Revision, null)
                    : new Found(FileState.Good, null, content, revision.Revision, $"The settings that this machine has under this name belong to a service from '{revision.Owner}'. They do not count for the one from '{owner}'.");
            }
            catch (NewerSettingsException exception)
            {
                state = FileState.Newer;
                problem = exception.Message;
            }
            catch (Exception exception) when (IsFailure(exception))
            {
                state = FileState.Damaged;
                problem = $"The file with the settings of this machine cannot be used: {exception.Message}";
            }
        }
        // A good current file needs no backup. Damage in the history must not make it unreadable.
        using SecureDirectory? earlier = Directory.Exists(Path.Combine(folder.AccessPath, EarlierFolder)) ? folder.OpenDirectory(EarlierFolder) : null;
        (int Number, string File)[] versions = earlier is null ? [] : [.. FindEarlier(earlier, name).OrderByDescending(static version => version.Number)];
        if (state == FileState.Missing && (versions.Length == 0 || versions[0].Number == 0))
        {
            // Nothing was ever saved, or a power cut came before the first version.
            return new Found(FileState.Missing, null, null, 0, null);
        }

        StoredRevision? backup = versions.Select(version => TryReadEarlier(earlier!, version, service, group, owner)).FirstOrDefault(static version => version is not null);
        problem += backup is null ? " No earlier version can be used either, so this machine sets nothing." : string.Create(CultureInfo.InvariantCulture, $" The earlier version {backup.Revision} counts instead.");
        return new Found(state, backup, null, 0, problem);
    }

    private static StoredRevision? TryReadEarlier(SecureDirectory earlier, (int Number, string File) version, string service, string group, string owner)
    {
        if (!version.File.EndsWith(".json", StringComparison.Ordinal)) return null;
        try
        {
            StoredRevision revision = StoredRevision.Parse(ReadFile(earlier, version.File), service, group);
            return revision.Revision == version.Number && revision.Owner == owner ? revision : null;
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            return null;
        }
    }

    /// <summary>Finds the files of the earlier versions of a group, such as <c>main.12.json</c>, and those that were damaged, such as <c>main.13.bad</c>.</summary>
    private static IEnumerable<(int Number, string File)> FindEarlier(SecureDirectory earlier, string name)
    {
        // A damaged file moved here can itself be a link. Count its number, but open backups only with SecureDirectory.OpenRead.
        foreach (string path in Directory.EnumerateFiles(earlier.AccessPath, name + ".*"))
        {
            string file = Path.GetFileName(path);
            string extension = Path.GetExtension(file);
            if (extension is not (".json" or ".bad") || !file.StartsWith(name + ".", StringComparison.Ordinal) || file.Length <= name.Length + 1 + extension.Length) continue;
            if (int.TryParse(file.AsSpan()[(name.Length + 1)..^extension.Length], NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number <= StoredRevision.MaxRevision) yield return (number, file);
        }
    }

    // At most a length, and nothing that a link points to.
    private static byte[] ReadFile(SecureDirectory folder, string name)
    {
        using FileStream file = folder.OpenRead(name);
        return ReadFile(file);
    }

    /// <summary>Reads at most one settings file, also for the file of an earlier version of Melody.</summary>
    internal static byte[] ReadFile(FileStream file) => ReadFile(file, MaxLength);

    private static byte[] ReadFile(FileStream file, int maxLength)
    {
        var content = new byte[maxLength + 1];
        try
        {
            int length = file.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
            return length <= maxLength ? content[..length] : throw new InvalidDataException($"It has more than {maxLength} bytes.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    private static bool HasContent(SecureDirectory folder, string name, byte[] content)
    {
        if (!File.Exists(Path.Combine(folder.AccessPath, name))) return false;
        try
        {
            return ReadFile(folder, name).AsSpan().SequenceEqual(content);
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string GetFileName(string service, string group) =>
        SettingsGroupName.FindWord(service, group) ?? throw new ArgumentException($"The group '{group}' cannot belong to {service}. {SettingsGroupName.Rule}.", nameof(group));

    private static bool IsFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException;
}

/// <summary>A newer version of Melody has written the settings of this machine.</summary>
internal sealed class NewerSettingsException(string message) : IOException(message);

/// <summary>One version of what this machine sets for a group: the content of its file.</summary>
internal sealed record StoredRevision
{
    /// <summary>The highest number that a file can have. No machine gets there, but a damaged file can.</summary>
    internal const int MaxRevision = 1_000_000_000;

    private const int KnownFormat = 1;

    /// <summary>Gets the version of this description.</summary>
    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets the number of this version. The first change makes the version 1.</summary>
    public required int Revision { get; init; }

    /// <summary>Gets when it was saved.</summary>
    public required DateTimeOffset Time { get; init; }

    /// <summary>Gets the service that has asked for it.</summary>
    public required string By { get; init; }

    /// <summary>Gets for whom the service has asked, such as the name of a PC.</summary>
    public string? For { get; init; }

    /// <summary>Gets the reason in the words of who has asked.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets who has allowed it for a person, or <see langword="null"/> when nobody was asked.</summary>
    public string? AllowedBy { get; init; }

    /// <summary>Gets the service that owns the group.</summary>
    public required string Service { get; init; }

    /// <summary>Gets the group that these values belong to.</summary>
    public required string Group { get; init; }

    /// <summary>Gets who vouches for the service, see <see cref="ServiceRule.Signer"/>.</summary>
    public required string Owner { get; init; }

    /// <summary>Gets all that this machine sets, also what this version of Melody does not know. Nobody changes this object.</summary>
    public required JsonObject Values { get; init; }

    /// <summary>Reads a file.</summary>
    /// <exception cref="NewerSettingsException">The file has a newer format.</exception>
    /// <exception cref="InvalidDataException">The content cannot be used. The message has no value of a setting.</exception>
    internal static StoredRevision Parse(byte[] json, string service, string group)
    {
        StoredRevision? revision;
        try
        {
            // First, because another format can have anything.
            using (JsonDocument document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("format", out JsonElement value)
                    || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int format) || format < KnownFormat)
                    throw new InvalidDataException("It has no format.");
                if (format > KnownFormat) throw new NewerSettingsException($"The file with the settings of this machine has the format {format}, and this version of Melody reads the format {KnownFormat}.");
            }

            // A JsonObject would only complain about a name that is there twice when somebody looks at it.
            using JsonDocument strict = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            revision = strict.Deserialize(StoredRevisionJson.Default.StoredRevision);

            // JsonObject leaves escaped characters unread until the values are written to the service.
            _ = revision!.Values.ToJsonString();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Its message can have a key, and a key can be private.
            throw new InvalidDataException("It is not the JSON that System writes.");
        }
        if (revision.Service != service || revision.Group != group) throw new InvalidDataException("It belongs to another service or group.");
        return revision.Revision is >= 0 and <= MaxRevision ? revision : throw new InvalidDataException("It has a number that no version has.");
    }

    /// <summary>Gets the content of the file.</summary>
    internal byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, StoredRevisionJson.Default.StoredRevision);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(StoredRevision))]
internal sealed partial class StoredRevisionJson : JsonSerializerContext;
