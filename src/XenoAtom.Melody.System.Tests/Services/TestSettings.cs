// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Schemas of settings as the generator of XenoAtom.JsonRpc writes them.</summary>
internal static class TestSettings
{
    /// <summary>A setting with a text of at most 20 characters.</summary>
    internal const string Zone = """ "zone": { "description": "The time zone.", "type": "string", "maxLength": 20, "default": "UTC" } """;

    /// <summary>Another setting.</summary>
    internal const string Place = """ "place": { "description": "Where it is.", "type": "string", "default": "" } """;

    /// <summary>A password that belongs to <see cref="Zone"/>.</summary>
    internal const string Password = """ "password": { "description": "The password of the zone.", "type": ["string", "null"], "default": null, "writeOnly": true, "x-secret": true, "x-belongs-to": ["zone"] } """;

    /// <summary>A dictionary whose entries can have a password, which belongs to the other two members.</summary>
    internal const string Networks = """
        "networks": {
          "description": "The networks.",
          "type": "object",
          "additionalProperties": {
            "description": "A network.",
            "type": "object",
            "properties": {
              "ssid": { "description": "The name that it sends.", "type": "string" },
              "isOpen": { "description": "Whether it needs no password.", "type": "boolean", "default": false },
              "password": { "description": "The password.", "type": ["string", "null"], "default": null, "minLength": 8, "maxLength": 63, "writeOnly": true, "x-secret": true, "x-belongs-to": ["ssid", "isOpen"] }
            },
            "required": ["ssid"],
            "additionalProperties": false
          },
          "default": {}
        }
        """;

    /// <summary>A dictionary with at most two entries by the hardware address of a card.</summary>
    internal const string Cards = """
        "cards": {
          "description": "The cards.",
          "type": "object",
          "maxProperties": 2,
          "additionalProperties": {
            "description": "A card.",
            "type": "object",
            "properties": {
              "address": { "description": "The address.", "type": "string", "x-format": "IPv4Prefix" },
              "gateway": { "description": "The router.", "type": ["string", "null"], "default": null, "x-format": "IPv4Address" }
            },
            "required": ["address"],
            "additionalProperties": false
          },
          "default": {},
          "x-key-format": "HardwareAddress"
        }
        """;

    /// <summary>Writes the schema of a group.</summary>
    internal static string Schema(string name, string members, SettingRisk risk = SettingRisk.None, bool isLive = false) =>
        $$"""{ "$schema": "http://json-schema.org/draft-07/schema#", "title": "{{name}}", "x-jsonrpc-schema": true, "description": "The settings.", "type": "object", "properties": { {{members}} }, "additionalProperties": false, "x-risk": "{{risk}}"{{(isLive ? ", \"x-live\": true" : "")}} }""";

    /// <summary>Writes the settings of a <c>service.json</c> with one group.</summary>
    internal static string Manifest(string name, string members, SettingRisk risk = SettingRisk.None) => $$""" "settings": { "{{name}}": {{Schema(name, members, risk)}} }""";

    /// <summary>Gives a service a group with the setting <see cref="Zone"/>.</summary>
    internal static ServiceEntry AddTo(ServiceEntry service, string name, SettingRisk risk = SettingRisk.None) =>
        service with { Manifest = service.Manifest with { Settings = new(service.Manifest.Settings) { [name] = Json(Schema(name, Zone, risk)) } } };

    internal static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
