// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Tests;

/// <summary>A group of settings that has newer ones beside old ones, and the conversion of its service. The old name of <c>x</c> is <c>x1</c>.</summary>
internal static class ReplacedSettings
{
    // A text with another name, a text that became a list, a list and a text that became one dictionary, and a dictionary with other members.
    internal const string Members = """
        "label1": { "description": "A name.", "type": "string", "maxLength": 9, "default": "old", "deprecated": true, "x-replaced-by": "label" },
        "label": { "description": "A name.", "type": "string", "maxLength": 9, "default": "new" },
        "host1": { "description": "A host.", "type": ["string", "null"], "default": null, "deprecated": true, "x-replaced-by": "hosts" },
        "hosts": { "description": "Hosts.", "type": "array", "items": { "type": "string" }, "default": [] },
        "servers1": { "description": "Servers.", "type": "array", "maxItems": 3, "items": { "type": "string" }, "default": [], "deprecated": true, "x-replaced-by": "sources" },
        "last1": { "description": "The last server.", "type": ["string", "null"], "default": null, "deprecated": true, "x-replaced-by": "sources" },
        "sources": {
          "description": "Sources.", "type": "object", "maxProperties": 4, "default": {},
          "additionalProperties": { "description": "A source.", "type": "object", "properties": { "order": { "description": "The order.", "type": "integer", "format": "int32", "default": 0 } }, "additionalProperties": false }
        },
        "cards1": {
          "description": "Cards.", "type": "object", "maxProperties": 2, "default": {}, "deprecated": true, "x-replaced-by": "nets",
          "additionalProperties": { "description": "A card.", "type": "object", "properties": { "ip": { "description": "The address.", "type": "string" } }, "required": ["ip"], "additionalProperties": false }
        },
        "nets": {
          "description": "Networks.", "type": "object", "default": {},
          "additionalProperties": { "description": "A network.", "type": "object", "properties": { "address": { "description": "The address.", "type": "string" }, "mtu": { "description": "The size.", "type": "integer", "format": "int32", "default": 9 } }, "required": ["address"], "additionalProperties": false }
        },
        "other": { "description": "Another one.", "type": "boolean", "default": false }
        """;

    /// <summary>Does what the service does: it gets the old values that somebody has set.</summary>
    internal static string Convert(string values)
    {
        JsonObject old = JsonNode.Parse(values)!.AsObject();
        var result = new JsonObject();
        if (old.ContainsKey("label1")) result["label"] = old["label1"]!.DeepClone();
        if (old.ContainsKey("host1")) result["hosts"] = old["host1"] is { } host ? new JsonArray(host.DeepClone()) : new JsonArray();
        if (old.ContainsKey("servers1") || old.ContainsKey("last1"))
        {
            var sources = new JsonObject();
            foreach (JsonNode? server in old["servers1"]?.AsArray() ?? []) sources[(string)server!] = new JsonObject { ["order"] = sources.Count + 1 };
            if (old["last1"] is { } last) sources[(string)last!] = new JsonObject { ["order"] = 9 };
            result["sources"] = sources;
        }
        if (old["cards1"] is JsonObject cards) result["nets"] = new JsonObject(cards.Select(static card => KeyValuePair.Create(card.Key, (JsonNode?)new JsonObject { ["address"] = card.Value!["ip"]!.DeepClone() })));
        return result.ToJsonString();
    }
}
