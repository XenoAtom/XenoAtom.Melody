// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>Questions of the tests.</summary>
internal static class Samples
{
    internal const int Width = 800, Height = 600;

    internal static SettingsQuestion Question(int number = 7, string? reason = "The present server is slow.", string? pc = "desk", string risk = "LosesConnection", string view = "1-1", params SettingDifference[] changes) =>
        new(new SettingsProposal(number, "melody.devlink", pc, "melody.network", risk), view, reason,
            changes.Length > 0 ? changes : [new("nameServers", "The name servers.", "set", new("nameServers", """["10.0.2.3"]""", "image"), new("nameServers", """["10.0.2.4"]""", "machine"), null, """["10.0.2.4"]""")]);

    /// <summary>Creates a question that does not fit on the screen.</summary>
    internal static SettingsQuestion LongQuestion() => Question(changes: [.. Enumerable.Range(1, 40).Select(static n => new SettingDifference($"setting{n}", "", "set", null, new($"setting{n}", "1", "machine"), null, "1"))]);

    /// <summary>A group with a setting of each kind.</summary>
    internal const string Schema = """
        {
          "$schema": "http://json-schema.org/draft-07/schema#", "title": "test.all", "x-jsonrpc-schema": true, "description": "Settings of each kind.", "type": "object",
          "properties": {
            "isOn": { "description": "Whether it does something.", "type": "boolean", "default": true },
            "mode": { "description": "How it does it.", "type": "string", "enum": ["Fast", "Slow"], "x-enum-descriptions": { "Fast": "In a hurry.", "Slow": "With care." }, "default": "Fast" },
            "count": { "description": "How often.", "type": "integer", "format": "int32", "minimum": 1, "maximum": 10, "default": 3 },
            "zone": { "description": "The time zone.", "type": ["string", "null"], "maxLength": 20, "default": null },
            "servers": { "description": "The servers.", "type": "array", "maxItems": 3, "items": { "type": "string", "minLength": 1 }, "default": [] },
            "account": { "description": "Whose password it is.", "type": ["string", "null"], "default": null },
            "password": { "description": "The password of the account.", "type": ["string", "null"], "minLength": 4, "default": null, "writeOnly": true, "x-secret": true, "x-belongs-to": ["account"] },
            "cards": {
              "description": "The cards.", "type": "object", "default": {},
              "additionalProperties": { "description": "A card.", "type": "object", "properties": { "address": { "description": "Its address.", "type": "string" } }, "required": ["address"], "additionalProperties": false }
            },
            "server": { "description": "The server of an earlier version.", "type": "string", "default": "", "deprecated": true, "x-replaced-by": "servers" }
          },
          "additionalProperties": false, "x-risk": "None"
        }
        """;

    /// <summary>What counts for <see cref="Schema"/>.</summary>
    internal static readonly SettingsState State = new("test.all", 2, "1-5", """{"count":4,"account":"me","password":{"$secret":true}}""",
    [
        new("isOn", "true", "default"), new("mode", "\"Fast\"", "image"), new("count", "4", "machine"), new("zone", "null", "default"), new("servers", """["a.example","b.example"]""", "image"),
        new("account", "\"me\"", "machine"), new("password", """{"$secret":true}""", "machine"), new("cards/eth0/address", "\"10.0.0.2/24\"", "machine"),
    ], []);

    /// <summary><see cref="Schema"/> for a group whose change can make the machine less safe. Such a group cannot have a password.</summary>
    internal static readonly string RiskySchema = string.Join('\n', Schema.Split('\n').Where(static line => !line.Contains("x-secret", StringComparison.Ordinal))).Replace("\"x-risk\": \"None\"", "\"x-risk\": \"WeakensSecurity\"", StringComparison.Ordinal);

    internal static SettingsSchema ParseSchema(string text = Schema)
    {
        using JsonDocument schema = JsonDocument.Parse(text);
        return SettingsSchema.Parse(schema.RootElement);
    }

    internal static uint[] Draw(PageState state, int width = Width, int height = Height)
    {
        var pixels = new uint[width * height];
        new PageView(state, width, height).Draw(new Dashboard.Canvas(pixels, width, height));
        return pixels;
    }

    /// <summary>Gets what a person reads.</summary>
    internal static ScreenText Read(PageState state, int width = Width, int height = Height) => ScreenText.Read(Draw(state, width, height), width, height);
}
