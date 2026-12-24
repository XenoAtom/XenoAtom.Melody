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

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// What this machine has set with a version of Melody whose settings were texts without groups. A value counts until its group has a file of its own, see <see cref="SettingsStore"/>. The file never
/// changes, because the other copy of the system can be such a version.
/// </summary>
internal sealed class EarlierSettings
{
    /// <summary>The file on a machine.</summary>
    internal const string FilePath = "/melody/state/settings.json";

    private const int KnownFormat = 1;

    private static readonly Logger Log = LogManager.GetLogger("services");

    // The values by the id of the service and the name of the setting.
    private readonly Dictionary<string, Dictionary<string, string>> _services;

    private EarlierSettings(Dictionary<string, Dictionary<string, string>> services) => _services = services;

    /// <summary>Reads the file. When it cannot be used, only the log tells it, because the machine has to start.</summary>
    /// <param name="path">The file. It does not have to exist.</param>
    internal static EarlierSettings Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new EarlierSettings([]);
            using FileStream stream = SecureDirectory.OpenReadPath(path);
            EarlierSettingsFile? file = JsonSerializer.Deserialize(SettingsStore.ReadFile(stream), EarlierSettingsJson.Default.EarlierSettingsFile);
            if (file is { Format: KnownFormat, Services: { } services } && services.Values.All(static values => values?.Values.All(static value => value is not null) == true)) return new EarlierSettings(services);
            Log.Error($"The settings of an earlier version of Melody do not count: {path} has another content than they have.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or LinuxException)
        {
            // The message of a JsonException can have a part of the content.
            Log.Error($"The settings of an earlier version of Melody do not count: {path} cannot be read ({(exception is JsonException ? "it is no JSON" : exception.Message)}).");
        }
        return new EarlierSettings([]);
    }

    /// <summary>Gets the values that a group still has.</summary>
    /// <param name="schema">The group.</param>
    internal JsonObject Read(SettingsSchema schema)
    {
        var values = new JsonObject();
        foreach ((string name, string text) in _services.GetValueOrDefault(schema.Name) ?? [])
        {
            switch (FindNewName(schema.Name, name))
            {
                case { } list when list is "servers" or "nameServers":
                    AddList(schema, values, list, text);
                    break;
                case { } useGpu:
                    values[useGpu] = text != "copy";
                    break;
            }
        }
        return values;
    }

    /// <summary>Gets the settings of a service that have a value and no new name, each with what replaces it, if something does.</summary>
    /// <param name="service">The id of the service.</param>
    internal IEnumerable<(string Name, string? Replacement)> FindLost(string service) => (_services.GetValueOrDefault(service) ?? []).Keys.Where(name => FindNewName(service, name) is null).Order(StringComparer.Ordinal)
        .Select(name => (name, (service, name) switch
        {
            ("melody.network", "address" or "gateway") => "A fixed address now belongs to a card: set 'cards/<hardware address>/address' of melody.network.",
            ("melody.update", "strict") => "Start the machine with melody.strict=1 instead.",
            _ => null,
        }));

    private static string? FindNewName(string service, string name) => (service, name) switch
    {
        ("melody.network", "dns") => "nameServers",
        ("melody.time", "servers") => "servers",
        ("melody.display", "way") => "useGpu",
        _ => null,
    };

    /// <summary>Reads a text with commas. The service has left out what was wrong in it, and the rest still counts.</summary>
    private static void AddList(SettingsSchema schema, JsonObject values, string name, string text)
    {
        var list = new JsonArray();
        values[name] = list;
        foreach (string item in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            list.Add((JsonNode)item);
            var problems = new List<SettingProblem>();
            SettingsChecker.Read(schema, SettingsLayers.ToElement(values), isLayer: true, problems);
            if (problems.Count > 0) list.RemoveAt(list.Count - 1);
        }
    }
}

/// <summary>The content of the file of <see cref="EarlierSettings"/>.</summary>
/// <param name="Format">Its format.</param>
/// <param name="Services">The values by the id of the service and the name of the setting.</param>
internal sealed record EarlierSettingsFile(int Format, Dictionary<string, Dictionary<string, string>>? Services);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EarlierSettingsFile))]
internal sealed partial class EarlierSettingsJson : JsonSerializerContext;
