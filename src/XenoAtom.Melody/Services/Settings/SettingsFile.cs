// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace XenoAtom.Melody.Services;

/// <summary>What a machine has set for some groups, as a file: <c>melody settings export</c> writes it for people, and <c>melody setup</c> for the first start of another disk.</summary>
/// <param name="Format">The version of this description.</param>
/// <param name="Groups">What the machine has set for each group, by its name: exactly what the machine has saved, also the old name of a setting and an entry that is removed.</param>
internal sealed record SettingsFile(int Format, Dictionary<string, JsonObject> Groups)
{
    private const int KnownFormat = 1;
    private const string Shape = """The file needs "format": 1 and "groups", which has an object for each group, and nothing else.""";

    // Letters such as ü stay readable. Nothing shows this file as HTML.
    private static readonly SettingsFileJson s_readable = new(new JsonSerializerOptions(SettingsFileJson.Default.Options) { WriteIndented = true, IndentSize = 2, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>Writes a file.</summary>
    /// <param name="groups">What the machine has set for each group.</param>
    /// <param name="isReadable">Whether people read it.</param>
    internal static byte[] Write(Dictionary<string, JsonObject> groups, bool isReadable = false) =>
        JsonSerializer.SerializeToUtf8Bytes(new SettingsFile(KnownFormat, groups), (isReadable ? s_readable : SettingsFileJson.Default).SettingsFile);

    /// <summary>Reads a file. It says nothing about the groups and their values, which only the machine knows.</summary>
    /// <param name="json">The content.</param>
    /// <returns>The groups.</returns>
    /// <exception cref="InvalidDataException">This is no such file. The message has nothing of the content, which can be private.</exception>
    internal static Dictionary<string, JsonObject> Read(ReadOnlyMemory<byte> json)
    {
        // Editors of Windows can write this mark at the beginning.
        if (json.Span.StartsWith("\uFEFF"u8)) json = json[3..];
        if (!Utf8.IsValid(json.Span)) throw new InvalidDataException("The file must be UTF-8.");
        try
        {
            using JsonDocument document = Parse(json);
            if (document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("format", out JsonElement format) && format.ValueKind == JsonValueKind.Number && !(format.TryGetInt32(out int number) && number == KnownFormat))
            {
                string version = format.GetRawText();
                throw new InvalidDataException(version.Length <= 16 ? $"The file has the format {version}, and this version of Melody only knows {KnownFormat}." : Shape);
            }
            if (document.Deserialize(SettingsFileJson.Default.SettingsFile) is not { Format: KnownFormat, Groups: { } groups }
                || groups.Any(static item => !ServiceName.IsValid(item.Key) || item.Value is null))
                throw new InvalidDataException(Shape);

            // JsonObject leaves escaped characters unread until the values are written.
            foreach (JsonObject values in groups.Values) _ = values.ToJsonString();
            return groups;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException(Shape);
        }
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> json)
    {
        try
        {
            return JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException exception)
        {
            // Only a name that is there twice has no line.
            throw new InvalidDataException(exception.LineNumber is { } line ? string.Create(CultureInfo.InvariantCulture, $"The file is not valid JSON. The first mistake is in line {line + 1}.") : "The file has a name twice in the same object.");
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsFileJson : JsonSerializerContext;
