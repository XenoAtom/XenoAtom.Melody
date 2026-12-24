// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.RegularExpressions;

namespace XenoAtom.Melody.Tool.Mcp;

/// <summary>Makes a text for an agent from one for a person: <c>'melody services why melody.time'</c> becomes <c>service_why {"service":"melody.time"}</c>.</summary>
internal static partial class McpText
{
    /// <summary>The tool for each command. A command with an argument gives it to the parameter, and those that have another tool without an argument come twice.</summary>
    private static readonly (string Command, string Tool, string? Parameter, string? Action)[] s_tools =
    [
        ("devices", "device_list", null, null),
        ("status", "device_status", null, null),
        ("hardware", "hardware_list", null, null),
        ("vm start", "device_power", null, "start"),
        ("vm stop", "device_power", null, "off"),
        ("vm reset", "device_power", null, "reset"),
        ("vm console", "device_console", null, null),
        ("power off", "device_power", null, "off"),
        ("power reboot", "device_power", null, "reboot"),
        ("services why", "service_why", "service", null),
        ("services log", "service_log", "service", null),
        ("services settings", "service_settings", "service", null),
        ("services start", "service_restart", "service", "start"),
        ("services stop", "service_restart", "service", "stop"),
        ("services restart", "service_restart", "service", null),
        ("services", "service_list", null, null),
        ("settings get", "settings_get", "group", null),
        ("settings set", "settings_change", null, null),
        ("settings undo", "settings_undo", null, null),
        ("settings", "settings_search", null, null),
        ("deploy", "service_deploy", "folder", null),
        ("undeploy", "service_undeploy", "service", null),
        ("packages", "package_list", null, null),
        ("install", "package_install", "package", null),
        ("remove", "package_remove", "package", null),
        ("undo", "package_undo", null, null),
        ("update", "image_deploy", "folder", null),
        ("rollback", "image_rollback", null, null),
        ("logs", "service_log", null, null),
        ("crashes", "crash_get", "crash", null),
        ("crashes", "crash_list", null, null),
        ("boot", "boot_trace", null, null),
        ("contracts", "contract_describe", "contract", null),
        ("contracts", "contract_list", null, null),
        ("call", "contract_call", "method", null),
    ];

    /// <summary>Replaces each command and each option that a text names.</summary>
    public static string Translate(string text) => NamedCommand.Replace(text, static match =>
    {
        string[] words = match.Groups["words"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (match.Groups["option"].Success)
        {
            return words[0] == "force" ? """device_claim {"force":true}""" : $"\"{words[0]}\"{(words.Length > 1 ? $": {Quote(words[1])}" : "")}";
        }

        int first = Array.FindIndex(words, static word => word.StartsWith("--", StringComparison.Ordinal));
        string[] positions = first < 0 ? words : words[..first], options = first < 0 ? [] : words[first..];
        foreach ((string command, string tool, string? parameter, string? action) in s_tools)
        {
            string[] names = command.Split(' ');
            if (positions.Length != names.Length + (parameter is null ? 0 : 1) || !positions.AsSpan(0, names.Length).SequenceEqual(names)) continue;
            var parameters = new List<string>();
            if (parameter is not null) parameters.Add($"\"{parameter}\":{Quote(positions[^1])}");
            if (action is not null) parameters.Add($"\"action\":{Quote(action)}");
            for (int i = 0; i + 1 < options.Length; i += 2) parameters.Add($"\"{options[i][2..]}\":{Quote(options[i + 1])}");
            return parameters.Count == 0 ? tool : $"{tool} {{{string.Join(',', parameters)}}}";
        }
        return match.Value;
    });

    private static string Quote(string text) => JsonSerializer.Serialize(text, ToolJson.Lines.String);

    [GeneratedRegex(@"'(?:melody |(?<option>--))(?<words>[^']+)'")]
    private static partial Regex NamedCommand { get; }
}
