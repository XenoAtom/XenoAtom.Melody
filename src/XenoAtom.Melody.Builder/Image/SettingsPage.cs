// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>The page of the docs with all settings of an image, from the schemas that the projects have published.</summary>
internal static class SettingsPage
{
    /// <summary>The command that writes the page again.</summary>
    internal const string Command = "dotnet run --project src/XenoAtom.Melody.Builder -- settings-page";

    /// <summary>Gets the path of the page.</summary>
    /// <param name="repoRoot">The folder of the repository.</param>
    internal static string GetPath(string repoRoot) => Path.Combine(repoRoot, "doc", "02-services", "10-all-settings.md");

    /// <summary>Writes the page for the image of Melody. Nothing is built, because each project has its schemas in the folder <c>contracts</c>, and a test compares them with the code.</summary>
    /// <param name="repoRoot">The folder of the repository.</param>
    /// <param name="cancellationToken">Ends the processes.</param>
    /// <returns>The text, with the line breaks of Unix.</returns>
    /// <exception cref="InvalidDataException">A schema is wrong, or two projects have the same group.</exception>
    internal static async Task<string> CreateAsync(string repoRoot, CancellationToken cancellationToken)
    {
        // The image for the work on Melody has all services of the other one.
        ImageProject[] images = await ImageProject.ReadAsync(ImageProject.GetDefaultPath(repoRoot, isDevelopment: true), artifactsDirectory: null, cancellationToken).ConfigureAwait(false);

        // System takes its own settings from the contracts.
        string system = Path.Combine(repoRoot, "src", "XenoAtom.Melody.Contracts", "XenoAtom.Melody.Contracts.csproj");
        return Write([.. ImageProject.GetServices(images).Prepend(system).SelectMany(ReadSchemas)]);
    }

    private static IEnumerable<SettingsSchema> ReadSchemas(string project)
    {
        string folder = Path.Combine(Path.GetDirectoryName(project)!, "contracts");
        foreach (string file in Directory.Exists(folder) ? Directory.GetFiles(folder, "*.schema.json") : [])
        {
            SettingsSchema schema;
            try
            {
                using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(file));
                schema = SettingsSchema.Parse(document.RootElement);
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException)
            {
                throw new InvalidDataException($"The schema '{file}' cannot be read: {exception.Message}", exception);
            }
            yield return schema;
        }
    }

    /// <summary>Writes the page for some groups.</summary>
    /// <exception cref="InvalidDataException">Two groups have the same name.</exception>
    internal static string Write(SettingsSchema[] groups)
    {
        SettingsSchema[] sorted = [.. groups.OrderBy(static group => group.Name, StringComparer.Ordinal)];
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i].Name == sorted[i - 1].Name) throw new InvalidDataException($"Two projects have the group '{sorted[i].Name}'.");
        }

        var page = new StringBuilder($"""
            # All Settings

            <!-- Do not edit this page. The builder writes it from the schemas in the folders contracts of the projects: {Command} -->

            This page lists the settings of System and the services in the Melody image. [Settings](09-settings.md) explains how to change them and what each risk means. Run `melody settings` to list all groups on your machine, including those from packages. Run `melody settings get <group>` to see the current values.

            The default is the value of the service. An image can have another one. A `*` in a path stands for the key of an entry.

            | Group | What it is for | Risk |
            | :--- | :--- | :--- |

            """.ReplaceLineEndings("\n"));
        foreach (SettingsSchema group in sorted) page.Append(CultureInfo.InvariantCulture, $"| [`{group.Name}`](#{group.Name.Replace(".", "")}) | {Escape(group.Description)} | `{group.Risk}` |\n");
        foreach (SettingsSchema group in sorted)
        {
            page.Append(CultureInfo.InvariantCulture, $"\n## {group.Name}\n\n{Escape(group.Description)} The risk is `{group.Risk}`.{(group.IsLive ? " The group is [live](09-settings.md#live-groups)." : "")}\n\n| Setting | Value | Default | Description |\n| :--- | :--- | :--- | :--- |\n");
            WriteMembers(page, group.Root, "");
        }
        return page.ToString();
    }

    private static void WriteMembers(StringBuilder page, SettingNode record, string path)
    {
        foreach (SettingMember member in record.Members)
        {
            string name = SettingPath.Append(path, member.Name);
            if (member.ReplacedBy is { } replacement)
            {
                // Nobody can change it any more, so its values and its entries are not here.
                page.Append(CultureInfo.InvariantCulture, $"| `{Escape(name)}` | | | `{Escape(SettingPath.Append(path, replacement))}` replaces this setting. |\n");
                continue;
            }
            page.Append(CultureInfo.InvariantCulture, $"| `{Escape(name)}` | {Escape(DescribeValue(member.Type))}{DescribeOwners(member)} | {DescribeDefault(member)} | {Escape(member.Type.Description)} |\n");
            if (member.Type.Shape == SettingShape.Dictionary) WriteMembers(page, member.Type.Element!, $"{name}/*");
        }
    }

    /// <summary>Says what a password belongs to, because nobody can change that without the password.</summary>
    private static string DescribeOwners(SettingMember member) => member.BelongsTo.Length == 0 ? "" : $" It belongs to {string.Join(" and ", member.BelongsTo.Select(static name => $"`{Escape(name)}`"))} in the same place.";

    /// <summary>Says which values are possible, in the words of the error messages.</summary>
    private static string DescribeValue(SettingNode type)
    {
        string text = type.Shape switch
        {
            SettingShape.Boolean => "`true` or `false`.",
            SettingShape.Integer or SettingShape.Number => $"{DescribeItem(type)}.",
            SettingShape.Choice => $"One of these names. {string.Join(" ", type.Choices.Select(static choice => $"`{choice.Name}`: {choice.Description}"))}",
            SettingShape.List => $"A list{DescribeCount(type, "values")}. Each one is {DescribeItem(type.Element!)}.",
            SettingShape.Dictionary => $"Entries by their key{DescribeCount(type, "entries")}. {SettingsChecker.DescribeKey(type)}",
            _ => $"{DescribeItem(type)}.",
        };
        return $"{char.ToUpperInvariant(text[0])}{text[1..]}{(type.CanBeNull ? " It can also have no value." : "")}";
    }

    /// <summary>Says what a simple value is, as a part of a sentence.</summary>
    private static string DescribeItem(SettingNode type) => type.Shape switch
    {
        SettingShape.Boolean => "`true` or `false`",
        SettingShape.Integer => $"a whole number{SettingsChecker.DescribeLimits(type)}",
        SettingShape.Number => $"a number{SettingsChecker.DescribeLimits(type)}",
        SettingShape.Choice => $"one of {string.Join(", ", type.Choices.Select(static choice => $"`{choice.Name}`"))}",
        _ => (type.Shape == SettingShape.Secret ? "a password" : type.Format is { } format ? TextFormats.Describe(format) : "a text") + (SettingsChecker.DescribeLength(type) is { Length: > 0 } length ? $" with {length}" : ""),
    };

    private static string DescribeCount(SettingNode type, string what) => type.MaxCount is { } count ? string.Create(CultureInfo.InvariantCulture, $" with at most {count} {what}") : "";

    private static string DescribeDefault(SettingMember member) => member.Default is not { } value ? "Required"
        : value.ValueKind == JsonValueKind.Null ? "No value"
        : value.ValueKind != JsonValueKind.Object && SettingText.Write(JsonNode.Parse(value.GetRawText())) is { Length: > 0 } text ? $"`{Escape(text)}`"
        : "Empty";

    /// <summary>Keeps a text inside of its cell, and without HTML.</summary>
    private static string Escape(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|").Replace("<", "&lt;");
}
