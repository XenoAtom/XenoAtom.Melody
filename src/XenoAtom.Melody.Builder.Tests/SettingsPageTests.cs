// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>The page of the docs with all settings.</summary>
[TestClass]
public sealed class SettingsPageTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ThePage_HasTheSettingsOfToday()
    {
        string root = StandaloneUefiBootTests.FindRepoRoot(), path = SettingsPage.GetPath(root);
        string expected = await SettingsPage.CreateAsync(root, TestContext.CancellationToken);
        string actual = File.Exists(path) ? (await File.ReadAllTextAsync(path, TestContext.CancellationToken)).ReplaceLineEndings("\n") : "";
        Assert.AreEqual(expected, actual, $"The settings have changed. Write '{path}' again, and look at the change: {SettingsPage.Command}");
        foreach (string group in (string[])["melody.display", "melody.machine", "melody.network", "melody.time"]) Assert.Contains($"\n## {group}\n", actual);
    }

    [TestMethod]
    public void EachKindOfSetting_IsDescribed()
    {
        SettingsSchema schema = Parse("sample.all", """
            "on": { "description": "Whether it is on.", "type": "boolean", "default": true },
            "count": { "description": "How many.", "type": "integer", "format": "int32", "minimum": 1, "maximum": 10, "default": 3 },
            "share": { "description": "A part.", "type": ["number", "null"], "format": "double", "maximum": 0.5, "default": null },
            "color": { "description": "A color.", "type": "string", "enum": ["red", "blue"], "x-enum-descriptions": { "red": "Like fire.", "blue": "Like water." }, "default": "red" },
            "label": { "description": "Its name, a|b or <c>.", "type": "string", "minLength": 1, "maxLength": 20, "default": "x" },
            "note": { "description": "More.", "type": "string", "default": "" },
            "sizes": { "description": "The sizes.", "type": "array", "items": { "type": "integer", "format": "uint8" }, "default": [] },
            "cards": {
              "description": "The cards.", "type": "object", "maxProperties": 4, "x-key-format": "HardwareAddress", "default": {},
              "additionalProperties": {
                "description": "A card.", "type": "object", "additionalProperties": false, "required": ["address"],
                "properties": { "address": { "description": "Its address.", "type": "string", "x-format": "IPv4Address" } }
              }
            },
            "adapters": {
              "description": "The cards of an earlier version.", "type": "object", "default": {}, "deprecated": true, "x-replaced-by": "cards",
              "additionalProperties": { "description": "A card.", "type": "object", "additionalProperties": false, "properties": { "ip": { "description": "Its address.", "type": "string", "default": "" } } }
            }
            """);
        string page = SettingsPage.Write([schema, Parse("sample.a", "\"x\": { \"description\": \"One.\", \"type\": \"string\", \"default\": \"\" }")]);
        Assert.Contains("\n| [`sample.a`](#samplea) | The group. | `LosesScreen` |\n| [`sample.all`](#sampleall) | The group. | `LosesScreen` |\n\n## sample.a\n", page);
        Assert.EndsWith("""

            ## sample.all

            The group. The risk is `LosesScreen`.

            | Setting | Value | Default | Description |
            | :--- | :--- | :--- | :--- |
            | `on` | `true` or `false`. | `true` | Whether it is on. |
            | `count` | A whole number from 1 to 10. | `3` | How many. |
            | `share` | A number, at most 0.5. It can also have no value. | No value | A part. |
            | `color` | One of these names. `red`: Like fire. `blue`: Like water. | `red` | A color. |
            | `label` | A text with 1 to 20 characters. | `x` | Its name, a\|b or &lt;c>. |
            | `note` | A text. | Empty | More. |
            | `sizes` | A list. Each one is a whole number. | Empty | The sizes. |
            | `cards` | Entries by their key with at most 4 entries. The key must be a hardware address such as 52:54:00:12:34:56. | Empty | The cards. |
            | `cards/*/address` | An IPv4 address such as 192.168.1.1. | Required | Its address. |
            | `adapters` | | | `cards` replaces this setting. |

            """.ReplaceLineEndings("\n"), page);
    }

    [TestMethod]
    public void APathCanBeUsedAsPrinted_AndAFormattedTextHasALengthToo()
    {
        string page = SettingsPage.Write([Parse("sample.all", """
            "a/b~c": { "description": "A name.", "type": "string", "x-format": "MachineName", "maxLength": 8, "default": "lab" },
            "text": { "description": "Some text.", "type": "string", "default": "{}" }
            """)]);
        Assert.Contains("| `a~1b~0c` |", page);
        Assert.Contains("at most 8 characters", page);
        Assert.Contains("| `text` | A text. | `{}` |", page);
    }

    [TestMethod]
    public void APassword_SaysWhatItBelongsTo()
    {
        string page = SettingsPage.Write([Parse("sample.login", """
            "networks": {
              "description": "The networks.", "type": "object", "default": {},
              "additionalProperties": {
                "description": "A network.", "type": "object", "additionalProperties": false, "required": ["ssid"],
                "properties": {
                  "ssid": { "description": "Its name.", "type": "string" },
                  "password": { "description": "Its password.", "type": ["string", "null"], "minLength": 8, "maxLength": 63, "default": null, "writeOnly": true, "x-secret": true, "x-belongs-to": ["ssid"] }
                }
              }
            },
            "code": { "description": "The code of the door.", "type": ["string", "null"], "default": null, "writeOnly": true, "x-secret": true }
            """)]);
        Assert.Contains("| `networks/*/password` | A password with 8 to 63 characters. It can also have no value. It belongs to `ssid` in the same place. | No value | Its password. |", page);
        Assert.Contains("| `code` | A password. It can also have no value. | No value | The code of the door. |", page);
    }

    [TestMethod]
    public void ALiveGroup_IsMarked()
    {
        string page = SettingsPage.Write([Parse("sample.a", "\"x\": { \"description\": \"One.\", \"type\": \"string\", \"default\": \"\" }", isLive: true)]);
        Assert.Contains("\nThe group. The risk is `LosesScreen`. The group is [live](09-settings.md#live-groups).\n", page);
    }

    [TestMethod]
    public void TwoGroupsWithOneName_AreRefused()
    {
        SettingsSchema schema = Parse("sample.a", "\"x\": { \"description\": \"One.\", \"type\": \"string\", \"default\": \"\" }");
        Assert.AreEqual("Two projects have the group 'sample.a'.", Assert.ThrowsExactly<InvalidDataException>(() => SettingsPage.Write([schema, schema])).Message);
    }

    private static SettingsSchema Parse(string name, string members, bool isLive = false) => SettingsSchema.Parse(JsonElement.Parse($$"""
        { "$schema": "http://json-schema.org/draft-07/schema#", "title": "{{name}}", "x-jsonrpc-schema": true, "description": "The group.", "type": "object", "properties": { {{members}} }, "additionalProperties": false, "x-risk": "LosesScreen"{{(isLive ? ", \"x-live\": true" : "")}} }
        """));
}
