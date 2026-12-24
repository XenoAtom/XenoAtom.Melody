// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;
using static XenoAtom.Melody.Services.SettingEditKind;

namespace XenoAtom.Melody.Tests.Services;

/// <summary>Settings that newer ones replace. A test writes the layers as JSON, with the old name <c>x1</c> of the newer <c>x</c>.</summary>
[TestClass]
public sealed class SettingsReplacingTests
{
    // A text with another name, a text that became a list, a list and a text that became one dictionary, and a dictionary with other members.
    private const string Members = """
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

    private static readonly SettingsSchema s_schema = SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(Members)));

    /// <summary>Does what the service does: it gets the old values that somebody has set.</summary>
    private static string Convert(string values)
    {
        JsonObject old = TestSchemas.Object(values);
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

    private static SettingsLayer[] Read(params (string Source, string? Json)[] layers) => [.. layers.Where(static layer => layer.Json is not null).Select(static layer =>
    {
        JsonObject raw = TestSchemas.Object(layer.Json!);
        JsonObject values = SettingsChecker.Read(s_schema, SettingsLayers.ToElement(raw), isLayer: true, []);
        return new SettingsLayer(layer.Source, values) { Ignored = SettingsLayers.RemoveIgnored(s_schema, values, raw.ContainsKey) };
    })];

    /// <summary>Converts what is necessary, and gets the values for the service.</summary>
    private static SettingsLayer[] Convert(SettingsLayer[] layers)
    {
        var converted = new List<(SettingConversion, JsonNode?)>();
        foreach (SettingMember member in s_schema.Root.Members)
        {
            if (SettingsLayers.FindConversion(s_schema, member.Name, layers) is not { } conversion) continue;
            Assert.IsNull(conversion.Problem);
            Assert.IsNull(SettingsLayers.ReadConverted(s_schema, member.Name, Convert(conversion.Values), out JsonNode? value));
            converted.Add((conversion, value));
        }
        return SettingsLayers.Replace(s_schema, layers, converted);
    }

    private static string Merge(string? image, string? machine, string? commandLine) =>
        SettingsLayers.Merge(s_schema, Convert(Read(("image", image), ("machine", machine), ("command-line", commandLine)))).ToJsonString();

    [TestMethod]
    [DataRow("{}", "{}", DisplayName = "Absent")]
    [DataRow("""{"host1":null}""", """{"hosts":[]}""", DisplayName = "Null")]
    [DataRow("""{"servers1":[]}""", "{}", DisplayName = "An empty list. The dictionary of the result has no entry for the service.")]
    [DataRow("""{"label1":""}""", """{"label":""}""", DisplayName = "An empty text")]
    [DataRow("""{"label1":"old"}""", """{"label":"old"}""", DisplayName = "The same as the default")]
    public void AbsentIsNotEmpty(string layer, string expected)
    {
        Assert.AreEqual(expected, Merge(layer, null, null));
        Assert.AreEqual(expected, Merge(null, layer, null));
        Assert.AreEqual(expected, Merge(null, null, layer));
    }

    [TestMethod]
    [DataRow("""{"label":"img"}""", """{"label1":""}""", """{"label":""}""", DisplayName = "A text")]
    [DataRow("""{"hosts":["img"]}""", """{"host1":null}""", """{"hosts":[]}""", DisplayName = "Null")]
    [DataRow("""{"sources":{"img":{}}}""", """{"servers1":[]}""", "{}", DisplayName = "An empty list")]
    [DataRow("""{"sources":{"img":{}}}""", """{"last1":null}""", "{}", DisplayName = "Null that becomes an empty dictionary")]
    [DataRow("""{"nets":{"img":{"address":"1"}}}""", """{"cards1":{}}""", "{}", DisplayName = "An empty dictionary")]
    public void AnEmptyOldValue_HidesTheWeakerSourcesAsAWhole(string weaker, string stronger, string expected)
    {
        Assert.AreEqual(expected, Merge(weaker, stronger, null));
        Assert.AreEqual(expected, Merge(weaker, null, stronger));
        Assert.AreEqual(expected, Merge(null, weaker, stronger));
    }

    // The first table of the plan, for a text, a list, a dictionary that was a list and a text, and a dictionary that was one before.
    [TestMethod]
    [DataRow("""{"label":"a"}""", """{"label1":"b"}""", """{"label":"b"}""")]
    [DataRow("""{"label1":"a"}""", """{"label":"b"}""", """{"label":"b"}""")]
    [DataRow("""{"label1":"a"}""", """{"label1":"b"}""", """{"label":"b"}""")]
    [DataRow("""{"label1":"a"}""", "{}", """{"label":"a"}""")]
    [DataRow("""{"hosts":["a"]}""", """{"host1":"b"}""", """{"hosts":["b"]}""")]
    [DataRow("""{"host1":"a"}""", """{"hosts":["b"]}""", """{"hosts":["b"]}""")]
    [DataRow("""{"host1":"a"}""", """{"hosts":[]}""", """{"hosts":[]}""")]
    [DataRow("""{"host1":"a"}""", """{"host1":"b"}""", """{"hosts":["b"]}""")]
    [DataRow("""{"sources":{"a":{}}}""", """{"servers1":["b"]}""", """{"sources":{"b":{"order":1}}}""")]
    [DataRow("""{"servers1":["a"]}""", """{"sources":{"b":{}}}""", """{"sources":{"a":{"order":1},"b":{}}}""")]
    [DataRow("""{"servers1":["a"]}""", """{"sources":{"a":null,"b":{}}}""", """{"sources":{"b":{}}}""")]
    [DataRow("""{"servers1":["a"]}""", """{"sources":{}}""", """{"sources":{"a":{"order":1}}}""")]
    [DataRow("""{"servers1":["a"]}""", """{"servers1":["b"]}""", """{"sources":{"b":{"order":1}}}""")]
    [DataRow("""{"servers1":["a"]}""", """{"last1":"b"}""", """{"sources":{"a":{"order":1},"b":{"order":9}}}""")]
    [DataRow("""{"servers1":["a"],"last1":"b"}""", """{"last1":null}""", """{"sources":{"a":{"order":1}}}""")]
    [DataRow("""{"nets":{"a":{"address":"1"}}}""", """{"cards1":{"b":{"ip":"2"}}}""", """{"nets":{"b":{"address":"2"}}}""")]
    [DataRow("""{"cards1":{"a":{"ip":"1"}}}""", """{"nets":{"b":{"address":"2"}}}""", """{"nets":{"a":{"address":"1"},"b":{"address":"2"}}}""")]
    [DataRow("""{"cards1":{"a":{"ip":"1"}}}""", """{"cards1":{"b":{"ip":"2"}}}""", """{"nets":{"a":{"address":"1"},"b":{"address":"2"}}}""")]
    [DataRow("""{"cards1":{"a":{"ip":"1"},"b":{"ip":"2"}}}""", """{"cards1":{"a":null}}""", """{"nets":{"b":{"address":"2"}}}""")]
    [DataRow("""{"cards1":{"a":{"ip":"1"}}}""", """{"cards1":{"a":null}}""", "{}")]
    public void ASourceUsesTheNewSettingOrTheOldOne(string weaker, string stronger, string expected)
    {
        Assert.AreEqual(expected, Merge(weaker, stronger, null));
        Assert.AreEqual(expected, Merge(weaker, null, stronger));
        Assert.AreEqual(expected, Merge(null, weaker, stronger));
    }

    [TestMethod]
    public void TheStrongestOldValue_IsTheOnlyOneToConvert()
    {
        SettingsLayer[] layers = Read(("image", """{"servers1":["a"]}"""), ("machine", """{"sources":{"b":{}}}"""), ("command-line", """{"last1":"c"}"""));
        SettingConversion conversion = SettingsLayers.FindConversion(s_schema, "sources", layers)!;

        // The machine has the newer setting, so the one of the image is all that is left of the old ones.
        Assert.AreEqual(new SettingConversion("sources", "command-line", "'last1'", """{"servers1":["a"],"last1":"c"}""", null), conversion);
        Assert.AreEqual("""{"sources":{"a":{"order":1},"c":{"order":9}}}""", SettingsLayers.Merge(s_schema, Convert(layers)).ToJsonString());

        Assert.AreEqual("'servers1' and 'last1'", SettingsLayers.FindConversion(s_schema, "sources", Read(("image", """{"last1":null,"servers1":[]}""")))!.Old);
        Assert.IsNull(SettingsLayers.FindConversion(s_schema, "sources", Read(("image", "{}"))));
        Assert.IsNull(SettingsLayers.FindConversion(s_schema, "other", Read(("image", """{"other":true,"label1":"a"}"""))));
        Assert.IsNull(SettingsLayers.FindConversion(s_schema, "label", Read(("image", """{"label1":"a"}"""), ("machine", """{"label":"b"}"""))));
    }

    [TestMethod]
    [DataRow("""{"label":"b","label1":"a"}""", """{"label":"b"}""", "label1")]
    [DataRow("""{"label":5,"label1":"a"}""", "{}", "label1", DisplayName = "A wrong new value does not bring the old one back")]
    [DataRow("""{"sources":{},"servers1":["a"],"last1":"b"}""", "{}", "servers1 last1", DisplayName = "An empty dictionary")]
    [DataRow("""{"nets":null,"cards1":{"a":{"ip":"1"}}}""", "{}", "cards1")]
    [DataRow("""{"hosts":["b"],"host1":null}""", """{"hosts":["b"]}""", "host1")]
    public void AnOldValueBesideTheNewOne_HasNoEffect(string layer, string expected, string ignored)
    {
        Assert.AreEqual(expected, Merge(null, layer, null));
        Assert.AreEqual(ignored, string.Join(' ', Read(("machine", layer))[0].Ignored));
    }

    [TestMethod]
    public void TooManyOldEntriesOfAllSources_CannotBeConverted()
    {
        SettingsLayer[] layers = Read(("image", """{"cards1":{"a":{"ip":"1"},"b":{"ip":"1"}}}"""), ("machine", """{"cards1":{"c":{"ip":"1"}}}"""));
        Assert.AreEqual("This can have at most 2 entries.", SettingsLayers.FindConversion(s_schema, "nets", layers)!.Problem);
    }

    [TestMethod]
    public void EachValueHasTheSourceOfTheOldOne()
    {
        List<LayeredValue> values = SettingsLayers.List(s_schema, Convert(Read(("image", """{"label1":"a","servers1":["b"]}"""), ("machine", """{"cards1":{"c":{"ip":"1"}}}"""), ("command-line", """{"sources":{"d":{}}}"""))));
        Assert.AreEqual("""label="a" image|hosts=[] default|sources/b/order=1 image|sources/d/order=0 default|nets/c/address="1" machine|nets/c/mtu=9 default|other=false default""",
            string.Join('|', values.Select(static value => $"{value.Path}={value.Value?.ToJsonString() ?? "null"} {value.Source}")));
    }

    [TestMethod]
    [DataRow("sources", """{"sources":{"a":{"order":1}},"other":"wrong","unknown":{}}""", null, DisplayName = "Only the setting itself counts")]
    [DataRow("sources", """{"label":"a"}""", "The service has not converted this to 'sources'.")]
    [DataRow("sources", """{"sources":{},"sources":{"a":{}}}""", "The service has not converted this to 'sources'.")]
    [DataRow("sources", "[]", "The service has not converted this to 'sources'.")]
    [DataRow("sources", "no", "The service has not converted this to 'sources'.")]
    [DataRow("sources", "", "The service has not converted this to 'sources'.")]
    [DataRow("sources", null, "The service has not converted this to 'sources'.")]
    [DataRow("sources", """{"\ud83d":1}""", "The service has not converted this to 'sources'.")]
    [DataRow("sources", """{"sources":null}""", "The service has converted this to something that 'sources' cannot have. This must be an object with an entry for each key. It cannot be null.")]
    [DataRow("sources", """{"sources":{"secret":{"order":"a"}}}""", "The service has converted this to something that 'sources' cannot have. This must be a whole number.")]
    [DataRow("sources", """{"sources":{"secret":null}}""", "The service has converted this to something that 'sources' cannot have. This must be an object with the members of the entry.")]
    [DataRow("sources", """{"sources":{"a":{},"b":{},"c":{},"d":{},"e":{}}}""", "The service has converted this to something that 'sources' cannot have. This can have at most 4 entries.")]
    [DataRow("label", """{"label":"0123456789"}""", "The service has converted this to something that 'label' cannot have. This must have at most 9 characters.")]
    public void WhatAServiceCanAnswer(string name, string? answer, string? expected)
    {
        Assert.AreEqual(expected, SettingsLayers.ReadConverted(s_schema, name, answer, out JsonNode? value));
        Assert.AreEqual(expected is null, value is not null);
    }

    [TestMethod]
    public void AnswerThatIsTooLarge()
    {
        string answer = new JsonObject { ["hosts"] = new JsonArray(new string('a', SettingsChecker.MaxBytes)) }.ToJsonString();
        Assert.AreEqual("The service has converted this to more than the 49152 bytes that it can get at its start.", SettingsLayers.ReadConverted(s_schema, "hosts", answer, out _));
    }

    /// <summary>Changes the machine, whose old values are converted first.</summary>
    private static string Apply(string? image, string machine, params SettingEdit[] edits)
    {
        JsonObject overrides = TestSchemas.Object(machine);
        JsonObject below = SettingsLayers.Merge(s_schema, Convert(Read(("image", image))));
        SettingsLayer[] converted = Convert(Read(("image", image), ("machine", machine)));
        var problems = new List<SettingProblem>();
        JsonObject? result = SettingsLayers.Apply(s_schema, overrides, below, edits, problems, converted[^1].Values);
        Assert.AreEqual(TestSchemas.Object(machine).ToJsonString(), overrides.ToJsonString(), "The values before the change stay as they are.");
        if (result is null) return string.Join('|', problems);

        // Only what the edits name can be different.
        string[] edited = [.. edits.Select(static edit => SettingPath.Parse(edit.Path)!).Select(static names => string.Join('/', names.Take(2)))];
        Assert.AreEqual(Describe(converted), Describe(Convert(Read(("image", image), ("machine", result.ToJsonString())))));
        return result.ToJsonString();

        string Describe(SettingsLayer[] layers) => string.Join('|', SettingsLayers.List(s_schema, layers).Where(value => !Array.Exists(edited, path => value.Path == path || value.Path.StartsWith(path + "/", StringComparison.Ordinal))));
    }

    private static SettingEdit Edit(string path, string? json) => new(path, Set, json);

    [TestMethod]
    [DataRow("label1", "\"a\"", "label")]
    [DataRow("host1", "null", "hosts")]
    [DataRow("servers1", "[]", "sources")]
    [DataRow("cards1/a/ip", "\"1\"", "nets")]
    [DataRow("cards1/a", null, "nets")]
    public void AnOldSetting_CannotChange(string path, string? json, string name)
    {
        string expected = $"{path}: '{name}' replaces this setting. Change '{name}' instead.";
        const string Machine = """{"label1":"b","host1":"b","servers1":["b"],"cards1":{"a":{"ip":"2"}}}""";
        if (json is not null) Assert.AreEqual(expected, Apply(null, Machine, Edit(path, json)));
        if (path.StartsWith("cards1", StringComparison.Ordinal)) Assert.AreEqual(expected, Apply(null, Machine, new SettingEdit(path, Remove)));
        Assert.AreEqual(expected, Apply(null, Machine, new SettingEdit(path, Reset)));

        // The PC says the same before it asks the machine.
        var problems = new List<SettingProblem>();
        Assert.IsNull(SettingsLayers.CreateEdit(s_schema, path, "1", problems));
        Assert.AreEqual(expected, Assert.ContainsSingle(problems).ToString());
    }

    [TestMethod]
    public void AnOldName_WorksInATextOfTheKernelCommandLine()
    {
        var problems = new List<SettingProblem>();
        JsonObject values = SettingsLayers.Assemble(s_schema, [("label1", "a"), ("servers1", "b,c"), ("cards1/d/ip", "1")], problems);
        Assert.IsEmpty(problems);
        Assert.AreEqual("""{"label1":"a","servers1":["b","c"],"cards1":{"d":{"ip":"1"}}}""", values.ToJsonString());
    }

    [TestMethod]
    [DataRow("""{"label1":"a"}""", "label", "\"b\"", """{"label1":"a","label":"b"}""")]
    [DataRow("""{"host1":null}""", "hosts", "[]", """{"host1":null,"hosts":[]}""")]
    public void TheNewValue_IsWrittenBesideTheOldOne(string machine, string path, string json, string expected) => Assert.AreEqual(expected, Apply(null, machine, Edit(path, json)));

    // The second table of the plan, for the entries of a dictionary.
    [TestMethod]
    [DataRow(null, """{"servers1":["a"]}""", "sources/b/order", "2", """{"servers1":["a"],"sources":{"a":{"order":1},"b":{"order":2}}}""", DisplayName = "Another entry")]
    [DataRow(null, """{"servers1":["a","b"]}""", "sources/b/order", "7", """{"servers1":["a","b"],"sources":{"a":{"order":1},"b":{"order":7}}}""", DisplayName = "A member of a converted entry")]
    [DataRow("""{"sources":{"i":{},"a":{}}}""", """{"servers1":["a"]}""", "sources/b/order", "2", """{"servers1":["a"],"sources":{"a":{"order":1},"i":null,"b":{"order":2}}}""", DisplayName = "What the old value hides stays hidden")]
    [DataRow("""{"servers1":["i"]}""", """{"servers1":[]}""", "sources/b/order", "2", """{"servers1":[],"sources":{"i":null,"b":{"order":2}}}""", DisplayName = "An empty old value hides all")]
    [DataRow("""{"cards1":{"i":{"ip":"1"},"j":{"ip":"2"}}}""", """{"cards1":{"i":null}}""", "nets/j/mtu", "5", """{"cards1":{"i":null},"nets":{"j":{"address":"2","mtu":5},"i":null}}""", DisplayName = "A removed old entry")]
    [DataRow("""{"cards1":{"i":{"ip":"1"}}}""", """{"cards1":{"a":{"ip":"2"}}}""", "nets/a/mtu", "5", """{"cards1":{"a":{"ip":"2"}},"nets":{"i":{"address":"1"},"a":{"address":"2","mtu":5}}}""", DisplayName = "The old entries of a weaker source are part of the result")]
    [DataRow("""{"sources":{"i":{"order":3}}}""", """{"servers1":["a"],"sources":{}}""", "sources/b/order", "2", """{"servers1":["a"],"sources":{"b":{"order":2}}}""", DisplayName = "The new setting is there already")]
    public void OneEntryCanChange(string? image, string machine, string path, string json, string expected) => Assert.AreEqual(expected, Apply(image, machine, Edit(path, json)));

    [TestMethod]
    [DataRow(null, """{"servers1":["a","b"]}""", Remove, "sources/a", """{"servers1":["a","b"],"sources":{"a":null,"b":{"order":2}}}""")]
    [DataRow(null, """{"servers1":["a"]}""", Remove, "sources/x", """{"servers1":["a"],"sources":{"a":{"order":1},"x":null}}""")]
    [DataRow(null, """{"servers1":["a","b"]}""", Reset, "sources/a", """{"servers1":["a","b"],"sources":{"b":{"order":2}}}""")]
    [DataRow("""{"sources":{"a":{}}}""", """{"servers1":["a","b"]}""", Reset, "sources/a", """{"servers1":["a","b"],"sources":{"b":{"order":2}}}""", DisplayName = "The entry of the image counts again")]
    [DataRow(null, """{"servers1":["a"]}""", Reset, "sources/x", """{"servers1":["a"]}""", DisplayName = "An entry that is not there")]
    [DataRow(null, """{"servers1":["a"],"last1":"b","other":true}""", Reset, "sources", """{"other":true}""")]
    [DataRow(null, """{"servers1":["a"],"other":true}""", Reset, "sources/a", """{"other":true}""", DisplayName = "The last entry")]
    [DataRow(null, """{"servers1":["a"],"sources":{"b":{}}}""", Reset, "sources/b", "{}", DisplayName = "The last entry beside an old value")]
    [DataRow(null, """{"servers1":["a"],"sources":{"b":{}}}""", Reset, "sources", "{}")]
    [DataRow("""{"sources":{"i":{}}}""", """{"servers1":["a"]}""", Reset, "sources/a", """{"servers1":["a"],"sources":{"i":null}}""", DisplayName = "An entry of the image stays hidden")]
    [DataRow(null, """{"label1":"a","label":"b"}""", Reset, "label", "{}")]
    [DataRow(null, """{"label1":"a"}""", Reset, "label", "{}")]
    [DataRow(null, """{"host1":null,"other":true}""", Reset, "hosts", """{"other":true}""")]
    public void RemoveAndReset(string? image, string machine, SettingEditKind kind, string path, string expected) => Assert.AreEqual(expected, Apply(image, machine, new SettingEdit(path, kind)));

    [TestMethod]
    public void SeveralEdits_WriteTheConvertedEntriesOnce() =>
        Assert.AreEqual("""{"servers1":["a","b"],"label1":"x","sources":{"a":null,"b":{"order":2},"c":{"order":3}},"label":"y"}""",
            Apply(null, """{"servers1":["a","b"],"label1":"x"}""", new SettingEdit("sources/a", Remove), Edit("sources/c/order", "3"), Edit("label", "\"y\"")));

    [TestMethod]
    public void AFailedConversion_LeavesOnlyTheEdit()
    {
        var problems = new List<SettingProblem>();
        JsonObject? result = SettingsLayers.Apply(s_schema, TestSchemas.Object("""{"servers1":["a"]}"""), TestSchemas.Object("""{"sources":{"i":{}}}"""), [Edit("sources/b/order", "2")], problems, converted: []);
        Assert.AreEqual("""{"servers1":["a"],"sources":{"b":{"order":2}}}""", result?.ToJsonString());
    }

    [TestMethod]
    public void AReset_DoesNotLoseWhatOnlyTheOtherCopyKnows()
    {
        const string Problem = "sources: The stored value has 'more', which this version of Melody does not know and would lose. The other copy of the system can change it.";
        const string Cards = """{"cards1":{"a":{"ip":"1","more":2}},"nets":{"b":{"address":"1"}}}""";
        Assert.AreEqual(Problem.Replace("sources", "nets"), Apply(null, Cards, new SettingEdit("nets", Reset)));
        Assert.AreEqual(Problem.Replace("sources", "nets/b"), Apply(null, Cards, new SettingEdit("nets/b", Reset)));
    }
}
