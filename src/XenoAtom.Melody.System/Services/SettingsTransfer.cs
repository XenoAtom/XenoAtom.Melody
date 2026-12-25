// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The settings of a machine for the first start of another disk.</summary>
/// <param name="Settings">The content of <see cref="SystemDiskLayout.SettingsFile"/>. A password is only a number there, see <see cref="SecretReference"/>.</param>
/// <param name="Secrets">The content of <see cref="SystemDiskLayout.SecretsFile"/>, or <see langword="null"/> without a password.</param>
internal sealed record TransferredSettings(byte[] Settings, byte[]? Secrets)
{
    /// <summary>Writes the files.</summary>
    /// <param name="groups">What the machine has set for each group.</param>
    /// <param name="secrets">The passwords that the groups name, by the name of the group and by their numbers.</param>
    internal static TransferredSettings Create(Dictionary<string, JsonObject> groups, Dictionary<string, Dictionary<int, NewSecret>> secrets) =>
        new(SettingsFile.Write(groups), secrets.Count == 0 ? null : TransferredSecrets.Write(secrets));

    /// <summary>Overwrites the passwords in the memory.</summary>
    internal void Clear() => CryptographicOperations.ZeroMemory(Secrets);
}

/// <summary>
/// The passwords for the first start of another disk. This is a file of its own, because everybody can read and write the format of <see cref="SettingsFile"/>, with <c>melody settings export</c> and
/// <c>melody settings apply</c>: neither the one nor the other accepts this file.
/// </summary>
/// <param name="Format">The version of this description.</param>
/// <param name="Secrets">The passwords of each group, by the numbers that the file with the settings has.</param>
internal sealed record TransferredSecrets(int Format, Dictionary<string, Dictionary<int, NewSecret>> Secrets)
{
    private const int KnownFormat = 1;

    internal static byte[] Write(Dictionary<string, Dictionary<int, NewSecret>> secrets) => JsonSerializer.SerializeToUtf8Bytes(new TransferredSecrets(KnownFormat, secrets), TransferredSecretsJson.Default.TransferredSecrets);

    /// <exception cref="InvalidDataException">This is no such file. The message has nothing of its content.</exception>
    internal static Dictionary<string, Dictionary<int, NewSecret>> Read(byte[] content)
    {
        try
        {
            if (JsonSerializer.Deserialize(content, TransferredSecretsJson.Default.TransferredSecrets) is { Format: KnownFormat, Secrets: { } secrets }
                && secrets.Values.All(static group => group is not null && group.All(static item => item.Key > 0 && IsUsable(item.Value)))) return secrets;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Its message can have a part of the content.
        }
        throw new InvalidDataException("The file with the passwords is not the JSON that System writes.");

        static bool IsUsable(NewSecret? secret) => secret is { Path: not null, BelongsTo: not null, Text: not null }
            && SettingsChecker.FindSecretProblem(null, secret.Text) is null && JsonNode.Parse(secret.BelongsTo) is JsonObject;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false)]
[JsonSerializable(typeof(TransferredSecrets))]
internal sealed partial class TransferredSecretsJson : JsonSerializerContext;

/// <summary>
/// The settings that <c>melody setup</c> takes along to another disk. The new <c>/melody</c> is empty, so the installer writes them as files beside the pairing. The first normal start of the new disk moves
/// them into the files of <see cref="SettingsStore"/>, before anything reads those.
/// </summary>
internal static class SettingsTransfer
{
    private static readonly Logger Log = LogManager.GetLogger("services");

    private static readonly SettingsAuthor s_author = new(SystemContracts.Provider, Reason: "Taken along by melody setup");

    /// <summary>Checks that the first revision will fit, including the author and reason that the new disk adds.</summary>
    internal static string? FindSizeProblem(string service, string group, JsonObject values) =>
        SettingsStore.FindSizeProblem(service, group, ServiceRule.ImageSigner, values, s_author, revision: 1);

    /// <summary>Gets the groups that can be taken along: those of the services of the image, and the one of System. A package is not on the new disk, so its settings stay behind.</summary>
    /// <param name="image">The plan of the image, without packages.</param>
    internal static IEnumerable<(string Service, SettingsSchema Schema)> GetGroups(BootPlan image) =>
    [
        .. image.Services.SelectMany(static service => service.Manifest.ReadSettings().Select(schema => (service.Id, schema))),
        .. MachineService.Declared.Values.Select(static schema => (MachineService.Group, SettingsSchema.Parse(schema))),
    ];

    /// <summary>Moves the settings from the first partition of the disk to the files of this machine, if they are there. It never throws, because the machine has to start without them too.</summary>
    /// <param name="espPartition">The partition that the boot loader was started from.</param>
    /// <param name="store">The files of this machine, on a disk.</param>
    /// <param name="image">The plan of the image.</param>
    internal static void Import(Guid espPartition, SettingsStore store, BootPlan image)
    {
        try
        {
            // Nearly every start finds nothing, and then writes nothing to the partition either.
            using (EspVolume? found = EspVolume.OpenRunning(espPartition, readOnly: true))
            {
                if (found is null || (!File.Exists(found.GetPath(SystemDiskLayout.SettingsFile)) && !File.Exists(found.GetPath(SystemDiskLayout.SecretsFile)))) return;
            }
            using EspVolume? esp = EspVolume.OpenRunning(espPartition, readOnly: false);
            if (esp is not null) Import(esp, store, image);
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            Log.Error(exception, "The first partition of the disk cannot be read or written, so the settings from the installation are still there. The next start tries it again.");
        }
    }

    /// <summary>Moves the settings from a partition.</summary>
    /// <param name="esp">The partition.</param>
    /// <param name="store">The files of this machine, on a disk.</param>
    /// <param name="image">The plan of the image.</param>
    /// <remarks>
    /// The files on the partition go away only when the disk has confirmed everything that they had, the passwords first. So a power cut can bring this method back at any point. A group with a file of its own is
    /// never written, and neither are its passwords: this method has saved it before, or a person has done so since then. The values are not judged here. The start of a service leaves out what is wrong, as it does
    /// with every file.
    /// </remarks>
    internal static void Import(EspVolume esp, SettingsStore store, BootPlan image)
    {
        (string Service, SettingsSchema Schema)[] groups = [.. GetGroups(image)];

        // No file of a group is larger, so neither are its values.
        Dictionary<string, JsonObject> transferred = Read(esp, SystemDiskLayout.SettingsFile, (groups.Length + 1) * SettingsStore.MaxLength, "settings", static content => SettingsFile.Read(content)) ?? [];
        Dictionary<string, Dictionary<int, NewSecret>> secrets = Read(esp, SystemDiskLayout.SecretsFile, (groups.Length + 1) * SettingsStore.MaxSecretsLength, "passwords", TransferredSecrets.Read) ?? [];

        bool hasSettings = transferred.Count > 0;
        bool isSaved = true;
        foreach ((string service, SettingsSchema schema) in groups)
        {
            if (transferred.Remove(schema.Name, out JsonObject? values)) isSaved &= TrySave(store, service, schema.Name, values, secrets.GetValueOrDefault(schema.Name) ?? []);
        }
        foreach (string unknown in transferred.Keys) Log.Warn($"The image has no settings group named '{unknown}'.");

        if (hasSettings && isSaved)
        {
            try
            {
                store.ConfirmImport();
            }
            catch (Exception exception) when (IsFailure(exception))
            {
                Log.Error(exception, "The disk did not confirm the settings from the installation.");
                isSaved = false;
            }
        }

        // Everybody who has the disk can read this partition. After a power cut between the two, only numbers are left.
        if (isSaved)
        {
            esp.EraseFile(SystemDiskLayout.SecretsFile);
            esp.EraseFile(SystemDiskLayout.SettingsFile);
        }
        else
        {
            Log.Warn("The settings from the installation remain on the first partition. System will try again at the next normal start.");
        }
    }

    /// <summary>Reads one of the files. When nobody can use its content, now or later, the log says so.</summary>
    /// <returns>The content, or <see langword="null"/>.</returns>
    private static T? Read<T>(EspVolume esp, string name, int maxLength, string what, Func<byte[], T> read) where T : class
    {
        try
        {
            if (esp.ReadFile(name, maxLength) is not { } content) return null;
            try
            {
                // JSON has no zeros. They come from an earlier start: it had saved everything, and the power has failed before the file was gone.
                if (!content.AsSpan().Contains((byte)0)) return read(content);
                Log.Info($"An earlier start began to erase the installation {what}. System will finish erasing them now.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }
        catch (InvalidDataException exception)
        {
            Log.Error($"System cannot import the {what} from the installation. {exception.Message}");
        }
        return null;
    }

    /// <returns>Whether the next start needs the values no more.</returns>
    private static bool TrySave(SettingsStore store, string service, string group, JsonObject values, Dictionary<int, NewSecret> secrets)
    {
        try
        {
            if (store.HasSaved(service, group))
            {
                Log.Info($"System kept the existing settings for {group}.");
                return true;
            }
            if (FindSizeProblem(service, group, values) is { } tooLarge)
            {
                Log.Error(tooLarge);
                return true; // No installer writes this, and a retry cannot make it fit.
            }
            Dictionary<int, NewSecret> added = GiveNumbers(values, secrets, store.LoadSecrets(service, group, ServiceRule.ImageSigner));
            SavedSettings saved = store.Save(service, group, ServiceRule.ImageSigner, values, s_author, [], expected: new StoredSettings(null, null), added);
            if (saved.Notice is not { } notice)
            {
                Log.Info($"System imported the settings for {group}.");
                return true;
            }
            Log.Error($"The disk did not confirm the settings for {group}. {notice}");
        }
        catch (Exception exception) when (exception is InvalidDataException || IsFailure(exception))
        {
            Log.Error(exception, $"The settings for {group} from the installation cannot be saved.");
        }
        return false;
    }

    /// <summary>Gives the passwords numbers that this disk has never used: a start before this one can have saved them already, but not the group.</summary>
    /// <param name="values">The values of the group. They get the new numbers.</param>
    /// <param name="secrets">The passwords by their old numbers.</param>
    /// <param name="stored">What this disk has for the group already.</param>
    /// <returns>The passwords by their new numbers. One that is missing keeps a number without a text, so the service and a person see that it is lost.</returns>
    /// <exception cref="IOException">The disk does not say which numbers it has used.</exception>
    private static Dictionary<int, NewSecret> GiveNumbers(JsonObject values, Dictionary<int, NewSecret> secrets, StoredSecrets stored)
    {
        HashSet<int> named = SettingsStore.GetNumbers(values);
        int last = stored.Last;
        if (last > SecretReference.MaxNumber - named.Count) throw new IOException(stored.Problem ?? "System has no number any more for another password.");
        var numbers = new Dictionary<int, int>();
        foreach (int old in named.OrderBy(secrets.ContainsKey).ThenBy(static number => number)) numbers.Add(old, ++last);
        SettingsStore.ReplaceNumbers(values, numbers);
        return secrets.Where(item => numbers.ContainsKey(item.Key)).ToDictionary(item => numbers[item.Key], static item => item.Value);
    }

    private static bool IsFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or LinuxException;
}
