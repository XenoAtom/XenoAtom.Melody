// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

/// <summary>Schemas as the generator of XenoAtom.JsonRpc writes them.</summary>
internal static class TestSchemas
{
    internal const string Start = "\"$schema\":\"http://json-schema.org/draft-07/schema#\",\"title\":\"melody.network\",\"x-jsonrpc-schema\":true,\"description\":\"The network.\",\"type\":\"object\"";

    internal const string End = "\"additionalProperties\":false,\"x-risk\":\"LosesConnection\"";

    internal const string Members = """
        "nameServers": { "description": "The name servers.", "type": "array", "maxItems": 3, "items": { "type": "string", "x-format": "IPAddress" }, "default": [] },
        "cards": {
          "description": "The cards.",
          "type": "object",
          "maxProperties": 2,
          "additionalProperties": {
            "description": "A card.",
            "type": "object",
            "properties": {
              "address": { "description": "The address.", "type": "string", "x-format": "IPv4Prefix" },
              "gateway": { "description": "The router.", "type": ["string", "null"], "default": null, "x-format": "IPv4Address" },
              "routes": {
                "description": "More routes.",
                "type": "object",
                "additionalProperties": {
                  "description": "A route.",
                  "type": "object",
                  "properties": { "metric": { "description": "The metric.", "type": "integer", "format": "uint8", "minimum": 0, "maximum": 255, "default": 1 } },
                  "additionalProperties": false
                },
                "default": {}
              }
            },
            "required": ["address"],
            "additionalProperties": false
          },
          "default": {},
          "x-key-format": "HardwareAddress"
        },
        "level": { "description": "How it logs.", "type": "string", "enum": ["Low", "High"], "x-enum-descriptions": { "Low": "Little.", "High": "Much." }, "default": "Low" },
        "retries": { "description": "How often it tries.", "type": ["integer", "null"], "format": "int32", "minimum": 1, "maximum": 10, "default": null },
        "delay": { "description": "The seconds between.", "type": "number", "format": "double", "minimum": 0.5, "default": 1.5 },
        "isQuiet": { "description": "Whether it is quiet.", "type": "boolean", "default": false },
        "label": { "description": "A name.", "type": "string", "minLength": 1, "maxLength": 4, "default": "card" }
        """;

    internal static SettingsSchema Network { get; } = SettingsSchema.Parse(Json(Group(Members)));

    /// <summary>Writes a group with these members.</summary>
    internal static string Group(string members) => $"{{{Start},\"properties\":{{{members}}},{End}}}";

    /// <summary>Reads a group with one setting "x".</summary>
    internal static SettingsSchema One(string type, string value) => SettingsSchema.Parse(Json(Group($"\"x\":{{\"description\":\"X.\",{type},\"default\":{value}}}")));

    internal static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    internal static JsonObject Object(string json) => JsonNode.Parse(json)!.AsObject();
}

[TestClass]
public sealed class SettingsSchemaTests
{
    [TestMethod]
    public void ReadsAGroup()
    {
        SettingsSchema schema = TestSchemas.Network;

        Assert.AreEqual(("melody.network", "The network.", SettingRisk.LosesConnection), (schema.Name, schema.Description, schema.Risk));
        Assert.AreEqual("nameServers cards level retries delay isQuiet label", string.Join(' ', schema.Root.Members.Select(static member => member.Name)));
        SettingNode servers = schema.Root.Find("nameServers")!.Type;
        Assert.AreEqual((SettingShape.List, 3, SettingShape.Text, TextFormat.IPAddress), (servers.Shape, servers.MaxCount, servers.Element!.Shape, servers.Element.Format));
        SettingNode cards = schema.Root.Find("cards")!.Type;
        Assert.AreEqual((SettingShape.Dictionary, 2, TextFormat.HardwareAddress, "A card."), (cards.Shape, cards.MaxCount, cards.KeyFormat, cards.Element!.Description));
        Assert.IsTrue(cards.Element.Find("address")!.IsRequired);
        Assert.IsFalse(cards.Element.Find("gateway")!.IsRequired);
        Assert.IsTrue(cards.Element.Find("gateway")!.Type.CanBeNull);
        CollectionAssert.AreEqual(new SettingChoice[] { new("Low", "Little."), new("High", "Much.") }, schema.Root.Find("level")!.Type.Choices);
        Assert.IsNull(schema.Root.Find("Level"));
    }

    [TestMethod]
    public void OnlyAMarkedGroup_IsLive()
    {
        Assert.IsFalse(TestSchemas.Network.IsLive);
        Assert.IsTrue(SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(TestSchemas.Members).Replace("\"x-risk\"", "\"x-live\":true,\"x-risk\""))).IsLive);
    }

    [TestMethod]
    [DataRow("\"type\":\"string\",\"pattern\":\"a\"", "\"a\"", "'x' has 'pattern', which this version of Melody does not know there")]
    [DataRow("\"$ref\":\"#/a\"", "1", "'x' has no type that this version of Melody knows")]
    [DataRow("\"type\":\"string\",\"$ref\":\"#/a\"", "\"\"", "'x' has '$ref', which this version of Melody does not know there")]
    [DataRow("\"type\":\"string\",\"x-format\":\"Color\"", "\"\"", "'x' has 'Color' for 'x-format', which this version of Melody does not know")]
    [DataRow("\"type\":\"string\",\"x-format\":\"0\"", "\"\"", "'x' has '0' for 'x-format', which this version of Melody does not know")]
    [DataRow("\"type\":\"boolean\",\"x-secret\":true", "false", "'x' has 'x-secret', which this version of Melody does not know there")]
    [DataRow("\"type\":\"string\",\"minimum\":1", "\"\"", "'x' has 'minimum', which this version of Melody does not know there")]
    [DataRow("\"type\":\"string\",\"minLength\":3,\"maxLength\":2", "\"\"", "'x' has a minimum length above the maximum")]
    [DataRow("\"type\":\"string\",\"maxLength\":-1", "\"\"", "'x' has a 'maxLength' that is not possible")]
    [DataRow("\"type\":\"string\",\"type\":\"string\"", "\"\"", "'x' has 'type' twice")]
    [DataRow("\"type\":[\"string\",\"integer\"]", "\"\"", "'x' has no type that this version of Melody knows")]
    [DataRow("\"type\":\"null\"", "null", "'x' has the type 'null', which is not possible there")]
    [DataRow("\"type\":\"string\",\"x-format\":\"IPAddress\"", "\"\"", "the default value of 'x' is not possible. This must be an address such as 192.168.1.1 or fd00::1.")]
    [DataRow("\"type\":\"string\"", "null", "the default value of 'x' is not possible. This must be a text.")]
    [DataRow("\"type\":\"string\",\"x-format\":\"HostAndPort\"", "\"Time.Example.com\"", "the default value of 'x' has another spelling than the usual one: \"time.example.com\"")]
    [DataRow("\"type\":\"integer\"", "1", "'x' has no 'format'")]
    [DataRow("\"type\":\"integer\",\"format\":\"double\"", "1", "'x' has the format 'double', which this version of Melody does not know")]
    [DataRow("\"type\":\"integer\",\"format\":\"int128\"", "1", "'x' has the format 'int128', which this version of Melody does not know")]
    [DataRow("\"type\":\"number\"", "1", "'x' has no 'format'")]
    [DataRow("\"type\":\"number\",\"format\":\"int32\"", "1", "'x' has the format 'int32', which this version of Melody does not know")]
    [DataRow("\"type\":\"integer\",\"format\":\"int32\",\"minimum\":5,\"maximum\":4", "4", "'x' has a minimum above the maximum")]
    [DataRow("\"type\":\"integer\",\"format\":\"int32\",\"minimum\":0.5,\"maximum\":4", "4", "'x' has a limit that its type cannot have")]
    [DataRow("\"type\":\"integer\",\"format\":\"uint8\",\"minimum\":0,\"maximum\":256", "4", "'x' has a limit that its type cannot have")]
    [DataRow("\"type\":\"integer\",\"format\":\"int32\",\"minimum\":0,\"maximum\":4", "5", "the default value of 'x' is not possible. This must be a whole number from 0 to 4.")]
    [DataRow("\"type\":\"string\",\"enum\":[],\"x-enum-descriptions\":{}", "\"\"", "'x' has no values, or one of them twice")]
    [DataRow("\"type\":\"string\",\"enum\":[\"A\",\"A\"],\"x-enum-descriptions\":{\"A\":\"A.\"}", "\"A\"", "'x' has no values, or one of them twice")]
    [DataRow("\"type\":\"string\",\"enum\":[\"A\",null],\"x-enum-descriptions\":{\"A\":\"A.\"}", "\"A\"", "'x' has a type and values that do not agree about null")]
    [DataRow("\"type\":\"string\",\"enum\":[\"A\"],\"x-enum-descriptions\":{}", "\"A\"", "'x' has no 'A'")]
    [DataRow("\"type\":[\"array\",\"null\"],\"items\":{\"type\":\"string\"}", "null", "'x' is a list or a dictionary that can be null")]
    [DataRow("\"type\":\"array\",\"items\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}", "[]", "a value of 'x' has the type 'array', which is not possible there")]
    [DataRow("\"type\":\"object\",\"additionalProperties\":{\"type\":\"string\"}", "{}", "an entry of 'x' is not an object")]
    [DataRow("\"type\":\"object\",\"additionalProperties\":{\"description\":\"A.\",\"type\":\"object\",\"properties\":{},\"additionalProperties\":true}", "{}", "an entry of 'x' must refuse what it does not know")]
    [DataRow("\"type\":\"object\",\"additionalProperties\":{\"description\":\"A.\",\"type\":\"object\",\"properties\":{},\"required\":[\"a\"],\"additionalProperties\":false}", "{}", "an entry of 'x' requires 'a', which it does not have")]
    [DataRow("\"type\":\"array\",\"items\":{\"type\":\"string\"}", "[\"private\"]", "the default value of 'x' must be an empty list")]
    [DataRow("\"type\":\"object\",\"additionalProperties\":{\"description\":\"A.\",\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}", "{\"private\":{}}", "the default value of 'x' must be an empty dictionary")]
    public void WhatItRefuses(string type, string value, string message)
    {
        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => TestSchemas.One(type, value)).Message);
    }

    [TestMethod]
    public void ReadsEachRisk()
    {
        foreach (SettingRisk risk in Enum.GetValues<SettingRisk>())
            Assert.AreEqual(risk, SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group("\"x\":{\"description\":\"X.\",\"type\":\"boolean\",\"default\":false}").Replace("LosesConnection", risk.ToString()))).Risk);
    }

    [TestMethod]
    [DataRow("\"x-risk\":\"LosesConnection\"", "\"x-live\":false", "the group has an 'x-live' that is not true")]
    [DataRow("\"x-risk\":\"LosesConnection\"", "\"x-live\":\"true\"", "the group has an 'x-live' that is not true")]
    [DataRow("\"x-risk\":\"LosesConnection\"", "\"x-risk\":\"All\"", "the group has 'All' for 'x-risk', which this version of Melody does not know")]
    [DataRow("\"x-risk\":\"LosesConnection\"", "\"required\":[]", "the group has 'required', which this version of Melody does not know there")]
    [DataRow("draft-07", "draft-08", "the group does not have the schema of a record")]
    [DataRow("\"x-jsonrpc-schema\":true", "\"x-jsonrpc-schema\":false", "the group does not have the schema of a record")]
    [DataRow("\"x-jsonrpc-schema\":true,", "", "the group has no 'x-jsonrpc-schema'")]
    [DataRow("\"The network.\"", "\" \"", "the group has no description")]
    [DataRow("\"additionalProperties\":false", "\"additionalProperties\":true", "the group must refuse what it does not know")]
    [DataRow("\"X.\"", "\"\"", "'x' has no description")]
    [DataRow("\"x\":", "\"a=b\":", "the group has the member 'a=b'. A name has 1 to 64 characters, and no control characters and no '='")]
    [DataRow(",\"default\":1", "", "'x' has no default value")]
    [DataRow("\"x-risk\":\"LosesConnection\"", "\"x-risk\":\"99\"", "the group has '99' for 'x-risk', which this version of Melody does not know")]
    public void WhatItRefusesOfTheGroup(string old, string changed, string message)
    {
        string schema = TestSchemas.Group("\"x\":{\"description\":\"X.\",\"type\":\"integer\",\"format\":\"int64\",\"default\":1}");
        Assert.HasCount(1, SettingsSchema.Parse(TestSchemas.Json(schema)).Root.Members);
        Assert.Contains(old, schema);

        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(schema.Replace(old, changed)))).Message);
    }

    [TestMethod]
    public void ReadsWhichSettingsAreReplaced()
    {
        SettingsSchema schema = SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group($"{Boolean("a", Replaced("c"))},{Boolean("b", Replaced("c"))},{Boolean("c")}")));
        CollectionAssert.AreEqual(new[] { "c", "c", null }, schema.Root.Members.Select(static member => member.ReplacedBy).ToArray());
    }

    [TestMethod]
    [DataRow("\"deprecated\":true", "'a' has only one of 'deprecated' and 'x-replaced-by'")]
    [DataRow("\"x-replaced-by\":\"c\"", "'a' has only one of 'deprecated' and 'x-replaced-by'")]
    [DataRow("\"deprecated\":false,\"x-replaced-by\":\"c\"", "'a' has a 'deprecated' that is not true")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":[\"c\"]", "'a' has a 'x-replaced-by' that is not a text")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":\"d\"", "'a' is replaced by 'd', which the group does not have")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":\"C\"", "'a' is replaced by 'C', which the group does not have")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":\"a\"", "'a' is replaced by itself")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":\"b\"", "'a' is replaced by 'b', which is replaced too")]
    [DataRow("\"deprecated\":true,\"x-replaced-by\":\"c\",\"x-secret\":true", "'a' has 'x-secret', which this version of Melody does not know there")]
    public void WhichReplacementsItRefuses(string mark, string message)
    {
        string schema = TestSchemas.Group($"{Boolean("a", mark)},{Boolean("b", Replaced("c"))},{Boolean("c")}");
        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(schema))).Message);
    }

    [TestMethod]
    public void OnlyASettingItself_CanBeReplaced()
    {
        string schema = TestSchemas.Group($$"""
            "d": { "description": "D.", "type": "object", "additionalProperties": { "description": "E.", "type": "object", "properties": { {{Boolean("a", Replaced("b"))}}, {{Boolean("b")}} }, "additionalProperties": false }, "default": {} }
            """);
        Assert.AreEqual("'d/*/a' has 'deprecated', which this version of Melody does not know there", Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(schema))).Message);
    }

    private static string Boolean(string name, string? mark = null) => $"\"{name}\":{{\"description\":\"X.\",\"type\":\"boolean\",\"default\":false{(mark is null ? "" : "," + mark)}}}";

    private static string Replaced(string name) => $"\"deprecated\":true,\"x-replaced-by\":\"{name}\"";

    [TestMethod]
    public void WhatIsNoSchemaAtAll()
    {
        foreach (string json in new[] { "null", "1", "[]", "{}", "\"a\"", TestSchemas.Group("\"\\uD83D\":{}"), TestSchemas.Group("\"x\":{\"description\":\"X.\",\"type\":\"string\",\"default\":\"\\uD83D\"}"), TestSchemas.Group("\"x\":null"), TestSchemas.Group("\"x\":1"), $"{{{TestSchemas.Start},\"properties\":[],{TestSchemas.End}}}" })
            Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(json)), json);
    }

    [TestMethod]
    public void DepthAndSize()
    {
        Assert.HasCount(1, SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(Nest(2, "\"items\":[]")))).Root.Members);
        Assert.Contains("reaches the level 7", Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(Nest(3, ""))))).Message);

        string large = TestSchemas.Group($"\"x\":{{\"description\":\"{new string('a', SettingsSchema.MaxBytes)}\",\"type\":\"boolean\",\"default\":false}}");
        Assert.Contains("at most 32768 are possible", Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(large))).Message);

        // A dictionary and its records are two levels. The group is the first one, and a list the last one.
        static string Nest(int dictionaries, string list)
        {
            string inner = list.Length > 0 ? "\"l\":{\"description\":\"L.\",\"type\":\"array\",\"items\":{\"type\":\"boolean\"},\"default\":[]}" : "";
            for (int i = 0; i < dictionaries; i++) inner = $"\"d\":{{\"description\":\"D.\",\"type\":\"object\",\"additionalProperties\":{{\"description\":\"E.\",\"type\":\"object\",\"properties\":{{{inner}}},\"additionalProperties\":false}},\"default\":{{}}}}";
            return inner;
        }
    }
}
