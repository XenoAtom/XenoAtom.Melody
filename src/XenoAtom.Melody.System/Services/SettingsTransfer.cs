// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The settings that <c>melody setup</c> takes along to another disk. The new <c>/melody</c> is empty, so the installer writes them as a file beside the pairing. The first normal start of the new disk moves
/// them into the files of <see cref="SettingsStore"/>, before anything reads those.
/// </summary>
/// <param name="Format">The version of this description.</param>
/// <param name="Groups">What the machine has set for each group, by its name: exactly what its file has, also the old name of a setting and an entry that is removed.</param>
internal sealed record SettingsTransfer(int Format, Dictionary<string, JsonObject> Groups)
{
    private const int KnownFormat = 1;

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

    /// <summary>Gets the content of the file.</summary>
    /// <param name="groups">What the machine has set for each group.</param>
    internal static byte[] ToJson(Dictionary<string, JsonObject> groups) => JsonSerializer.SerializeToUtf8Bytes(new SettingsTransfer(KnownFormat, groups), SettingsTransferJson.Default.SettingsTransfer);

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
                if (found is null || !File.Exists(found.GetPath(SystemDiskLayout.SettingsFile))) return;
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
    /// The file on the partition goes away only when the disk has confirmed everything that it had. So a power cut can bring this method back at any point. A group with a file of its own is never written:
    /// this method has saved it before, or a person has done so since then. The values are not judged here. The start of a service leaves out what is wrong, as it does with every file.
    /// </remarks>
    internal static void Import(EspVolume esp, SettingsStore store, BootPlan image)
    {
        (string Service, SettingsSchema Schema)[] groups = [.. GetGroups(image)];
        Dictionary<string, JsonObject> transferred = [];
        try
        {
            // No file of a group is larger, so neither are its values.
            if (esp.ReadFile(SystemDiskLayout.SettingsFile, (groups.Length + 1) * SettingsStore.MaxLength) is not { } content) return;

            // JSON has no zeros. They come from an earlier start: it had saved everything, and the power has failed before the file was gone.
            if (content.AsSpan().Contains((byte)0)) Log.Info("An earlier start began to erase the installation settings. System will finish erasing them now.");
            else transferred = Parse(content);
        }
        catch (InvalidDataException exception)
        {
            Log.Error($"System cannot import the settings from the installation. {exception.Message}");
        }

        bool hasSettings = transferred.Count > 0;
        bool isSaved = true;
        foreach ((string service, SettingsSchema schema) in groups)
        {
            if (transferred.Remove(schema.Name, out JsonObject? values)) isSaved &= TrySave(store, service, schema.Name, values);
        }
        foreach (string unknown in transferred.Keys)
        {
            // A malformed name can contain private text. Only log names that an image could declare.
            Log.Warn(ServiceName.IsValid(unknown) ? $"The image has no settings group named '{unknown}'." : "The installation contains an invalid settings group name.");
        }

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

        // Everybody who has the disk can read this partition.
        if (isSaved) esp.EraseFile(SystemDiskLayout.SettingsFile);
        else Log.Warn("The settings from the installation remain on the first partition. System will try again at the next normal start.");
    }

    /// <returns>Whether the next start needs the values no more.</returns>
    private static bool TrySave(SettingsStore store, string service, string group, JsonObject values)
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
            SavedSettings saved = store.Save(service, group, ServiceRule.ImageSigner, values, s_author, [], expected: new StoredSettings(null, null));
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

    private static Dictionary<string, JsonObject> Parse(byte[] json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (document.Deserialize(SettingsTransferJson.Default.SettingsTransfer) is not { Format: KnownFormat, Groups: { } groups } || groups.Values.Any(static values => values is null)) throw new InvalidDataException("The file does not have the expected format.");

            // JsonObject leaves escaped characters unread until the values are written.
            foreach (JsonObject values in groups.Values) _ = values.ToJsonString();
            return groups;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Its message can have a part of the content.
            throw new InvalidDataException("It is not the JSON that System writes.");
        }
    }

    private static bool IsFailure(Exception exception) => exception is IOException or UnauthorizedAccessException or LinuxException;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SettingsTransfer))]
internal sealed partial class SettingsTransferJson : JsonSerializerContext;
