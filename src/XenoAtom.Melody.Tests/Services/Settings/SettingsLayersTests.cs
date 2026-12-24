// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;
using static XenoAtom.Melody.Services.SettingEditKind;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class SettingsLayersTests
{
    private const string ImageJson = """{"label":"img","cards":{"#1":{"address":"10.0.0.1/8","gateway":"10.0.0.9"}}}""";

    /// <summary>The texts of these tests have #1 and #2 for the hardware addresses of two cards.</summary>
    private static string Expand(string text) => text.Replace("#1", "52:54:00:00:00:01").Replace("#2", "52:54:00:00:00:02");

    private static string Shorten(string text) => text.Replace("52:54:00:00:00:01", "#1").Replace("52:54:00:00:00:02", "#2");

    private static SettingsLayer Layer(string source, string json) => new(source, TestSchemas.Object(Expand(json)));

    private static string Merge(params SettingsLayer[] layers) => Shorten(SettingsLayers.Merge(TestSchemas.Network, layers).ToJsonString());

    private static SettingEdit Set(string path, string json) => new(path, SettingEditKind.Set, json);

    private static string Apply(string overrides, params SettingEdit[] edits)
    {
        JsonObject before = TestSchemas.Object(Expand(overrides));
        var problems = new List<SettingProblem>();
        JsonObject? result = SettingsLayers.Apply(TestSchemas.Network, before, TestSchemas.Object(Expand(ImageJson)), [.. edits.Select(static edit => edit with { Path = Expand(edit.Path) })], problems);
        Assert.AreEqual(problems.Count == 0, result is not null);
        Assert.AreEqual(TestSchemas.Object(Expand(overrides)).ToJsonString(), before.ToJsonString(), "The values before the change stay as they are.");
        return Shorten(result?.ToJsonString() ?? string.Join('|', problems));
    }

    [TestMethod]
    public void LastSourceWins()
    {
        Assert.AreEqual("""{"level":"High","label":"cmd"}""", Merge(Layer("image", """{"label":"img","level":"Low"}"""), Layer("machine", """{"label":"own","level":"High"}"""), Layer("command-line", """{"label":"cmd"}""")));
        Assert.AreEqual("{}", Merge());
    }

    [TestMethod]
    public void AListComesFromOneSource() => Assert.AreEqual("""{"nameServers":[]}""", Merge(Layer("image", """{"nameServers":["10.0.0.1"]}"""), Layer("machine", """{"nameServers":[]}""")));

    /// <summary>The router of the image never meets the address of the machine.</summary>
    [TestMethod]
    public void AnEntryComesFromOneSource()
    {
        Assert.AreEqual(
            """{"cards":{"#1":{"address":"10.0.0.2/8"},"#2":{"address":"10.0.0.3/8"}}}""",
            Merge(Layer("image", """{"cards":{"#1":{"address":"10.0.0.1/8","gateway":"10.0.0.9"}}}"""), Layer("machine", """{"cards":{"#1":{"address":"10.0.0.2/8"},"#2":{"address":"10.0.0.3/8"}}}""")));
    }

    [TestMethod]
    public void AnEntryCanBeHiddenAndComeBack()
    {
        SettingsLayer image = Layer("image", ImageJson), hidden = Layer("machine", """{"cards":{"#1":null}}""");

        Assert.AreEqual("""{"label":"img"}""", Merge(image, hidden));
        Assert.AreEqual("""{"cards":{"#1":{"address":"10.0.0.5/8"}},"label":"img"}""", Merge(image, hidden, Layer("command-line", """{"cards":{"#1":{"address":"10.0.0.5/8"}}}""")));
    }

    [TestMethod]
    public void EachValueHasItsSource()
    {
        List<LayeredValue> values = SettingsLayers.List(TestSchemas.Network, Layer("image", ImageJson), Layer("machine", """{"retries":null,"level":"Low","cards":{"#2":{"address":"10.0.0.3/8","routes":{"a/b":{"metric":7}}}}}"""));

        Assert.AreEqual("""
            nameServers=[] default
            cards/#1/address="10.0.0.1/8" image
            cards/#1/gateway="10.0.0.9" image
            cards/#2/address="10.0.0.3/8" machine
            cards/#2/gateway=null default
            cards/#2/routes/a~1b/metric=7 machine
            level="Low" machine
            retries=null machine
            delay=1.5 default
            isQuiet=false default
            label="img" image
            """.ReplaceLineEndings("\n"), Shorten(string.Join('\n', values.Select(static value => $"{value.Path}={value.Value?.ToJsonString() ?? "null"} {value.Source}"))));
        Assert.AreEqual("The router.", values[2].Description);
    }

    /// <summary>A value that is the same as the default, one that was reset, and an entry that was removed are three things.</summary>
    [TestMethod]
    public void SetResetAndRemove()
    {
        Assert.AreEqual("""{"level":"Low"}""", Apply("{}", Set("level", "\"Low\"")));
        Assert.AreEqual("{}", Apply("""{"level":"Low"}""", new SettingEdit("level", Reset)));
        Assert.AreEqual("{}", Apply("{}", new SettingEdit("level", Reset)));
        Assert.AreEqual("""{"cards":{"#1":null}}""", Apply("{}", new SettingEdit("cards/#1", Remove)));
        Assert.AreEqual("{}", Apply("""{"cards":{"#1":null}}""", new SettingEdit("cards/#1", Reset)));
        Assert.AreEqual("""{"cards":{"#2":null}}""", Apply("""{"cards":{"#1":null,"#2":null}}""", new SettingEdit("cards/#1", Reset)));
        Assert.AreEqual("{}", Apply("""{"cards":{"#1":null,"#2":null}}""", new SettingEdit("cards", Reset)));
        Assert.AreEqual("""{"retries":null}""", Apply("{}", Set("retries", "null")));
    }

    [TestMethod]
    public void OneMemberOfAnEntry()
    {
        // The other members come from the entry that counts now
        Assert.AreEqual("""{"cards":{"#1":{"address":"10.0.0.2/8","gateway":"10.0.0.9"}}}""", Apply("{}", Set("cards/#1/address", "\"10.0.0.2/8\"")));
        Assert.AreEqual("""{"cards":{"#1":{"address":"10.0.0.3/8","gateway":"10.0.0.8"}}}""", Apply("""{"cards":{"#1":{"address":"10.0.0.3/8"}}}""", Set("cards/#1/gateway", "\"10.0.0.8\"")));

        // A new one, and one that the machine hides, begin empty
        Assert.AreEqual("""{"cards":{"#2":{"address":"10.0.0.2/8"}}}""", Apply("{}", Set("cards/#2/address", "\"10.0.0.2/8\"")));
        Assert.AreEqual("""{"cards":{"#1":{"address":"10.0.0.2/8"}}}""", Apply("""{"cards":{"#1":null}}""", Set("cards/#1/address", "\"10.0.0.2/8\"")));
        Assert.AreEqual("cards/#2/address: This is missing. Each entry needs it.", Apply("{}", Set("cards/#2/gateway", "\"10.0.0.2\"")));

        // Two edits of one entry, in any order
        Assert.AreEqual("""{"cards":{"#2":{"gateway":"10.0.0.9","address":"10.0.0.2/8"}}}""", Apply("{}", Set("cards/#2/gateway", "\"10.0.0.9\""), Set("cards/#2/address", "\"10.0.0.2/8\"")));
    }

    [TestMethod]
    public void EntriesInsideOfAnEntry()
    {
        string stored = """{"cards":{"#1":{"address":"10.0.0.2/8","routes":{"a":{"metric":7}}}}}""";

        Assert.AreEqual(stored.Replace("7", "9"), Apply(stored, Set("cards/#1/routes/a/metric", "9")));
        Assert.AreEqual(stored.Replace("}}}}}", "},\"b\":{\"metric\":1}}}}}"), Apply(stored, Set("cards/#1/routes/b/metric", "1")));
        Assert.AreEqual(stored.Replace("{\"metric\":7}", "{}"), Apply(stored, Set("cards/#1/routes/a", "{}")));
        Assert.AreEqual(stored.Replace("\"a\":{\"metric\":7}", ""), Apply(stored, new SettingEdit("cards/#1/routes/a", Remove)));
        Assert.AreEqual("""{"cards":{"#1":{"address":"10.0.0.1/8","gateway":"10.0.0.9","routes":{"b":{"metric":1}}}}}""", Apply("{}", Set("cards/#1/routes/b/metric", "1")));
    }

    [TestMethod]
    public void OneSpellingOfKeysAndValues()
    {
        Assert.AreEqual("""{"cards":{"52:54:00:ab:cd:ef":{"address":"10.0.0.2/8"}}}""", Apply("{}", Set("cards/52-54-00-AB-CD-EF", """{"address":" 10.0.0.2/8"}""")));

        // Somebody has written the file by hand
        Assert.AreEqual("""{"cards":{"52-54-00-AB-CD-EF":{"address":"10.0.0.3/8"}}}""", Apply("""{"cards":{"52-54-00-AB-CD-EF":{"address":"10.0.0.2/8"}}}""", Set("cards/52:54:00:ab:cd:ef/address", "\"10.0.0.3/8\"")));
    }

    [TestMethod]
    [DataRow("other", "1", "other: There is no such setting.")]
    [DataRow("", "1", "There is no such setting.")]
    [DataRow("level/a", "1", "level/a: There is no such setting.")]
    [DataRow("nameServers/0", "1", "nameServers/0: There is no such setting.")]
    [DataRow("cards/a/address", "1", "cards/a/address: There is no such setting.")]
    [DataRow("cards/#1/mtu", "1", "cards/#1/mtu: There is no such setting.")]
    [DataRow("cards", "{}", "cards: This has entries. Set each of them for itself.")]
    [DataRow("cards/#1", "null", "cards/#1: This must be an object with the members of the entry.")]
    [DataRow("cards/#1", """{"address":"10.0.0.1/8","address":"10.0.0.2/8"}""", "cards/#1/address: This is there twice.")]
    [DataRow("cards/#1/routes", "{}", "cards/#1/routes: This has entries. Set each of them for itself.")]
    [DataRow("level", "\"high\"", "level: This must be one of: Low, High.")]
    [DataRow("level", "High", "level: The value is not JSON.")]
    [DataRow("level", null, "level: The value is not JSON.")]
    [DataRow("level", "\"High\" 1", "level: The value is not JSON.")]
    public void WhatCannotBeSet(string path, string? json, string problem) => Assert.AreEqual(problem, Apply("{}", new SettingEdit(path, SettingEditKind.Set, json)));

    [TestMethod]
    public void WhatCannotBeRemovedOrReset()
    {
        Assert.AreEqual("level: Only an entry can be removed. A reset brings back the value of the image or the default.", Apply("{}", new SettingEdit("level", Remove)));
        Assert.AreEqual("cards/#1/gateway: Only an entry can be removed. Set this member to another value.", Apply("{}", new SettingEdit("cards/#1/gateway", Remove)));
        Assert.AreEqual("cards/#1/gateway: An entry comes from one place as a whole. Set this member to another value, or reset the entry.", Apply("{}", new SettingEdit("cards/#1/gateway", Reset)));
        Assert.AreEqual("level: Only an edit that sets something has a value.", Apply("{}", new SettingEdit("level", Reset, "1")));
    }

    [TestMethod]
    public void EditsThatOverlap()
    {
        Assert.AreEqual("level: Another edit changes the same.", Apply("{}", Set("level", "\"Low\""), new SettingEdit("level", Reset)));
        Assert.AreEqual("cards/#1/address: Another edit changes the same.", Apply("{}", new SettingEdit("cards", Reset), Set("cards/#1/address", "\"10.0.0.2/8\"")));
        Assert.AreEqual("cards/#1: Another edit changes the same.", Apply("{}", Set("cards/52-54-00-00-00-01/address", "\"10.0.0.2/8\""), new SettingEdit("cards/#1", Remove)));
        Assert.AreEqual("""{"level":"High","cards":{"#1":null}}""", Apply("{}", Set("level", "\"High\""), new SettingEdit("cards/#1", Remove)));
    }

    /// <summary>One wrong edit, and none of them counts.</summary>
    [TestMethod]
    public void AllOrNothing() => Assert.AreEqual("retries: This must be a whole number from 1 to 10.|other: There is no such setting.", Apply("{}", Set("level", "\"High\""), Set("retries", "11"), Set("other", "1")));

    /// <summary>The other copy of the system can know more settings and more values.</summary>
    [TestMethod]
    public void WhatThisVersionDoesNotKnowStays()
    {
        string stored = """{"new":{"a":1},"level":"Extreme","cards":{"#1":{"address":"10.0.0.2/8","vlan":5}}}""";

        Assert.AreEqual(stored.Replace("}}}", "}},\"retries\":3}"), Apply(stored, Set("retries", "3")));
        Assert.AreEqual(stored.Replace("10.0.0.2", "10.0.0.7"), Apply(stored, Set("cards/#1/address", "\"10.0.0.7/8\"")));
        Assert.AreEqual(stored.Replace("Extreme", "Low"), Apply(stored, Set("level", "\"Low\"")));

        const string lost = "The stored value has 'vlan', which this version of Melody does not know and would lose. The other copy of the system can change it.";
        Assert.AreEqual($"cards/#1: {lost}", Apply(stored, new SettingEdit("cards/#1", Remove)));
        Assert.AreEqual($"cards/#1: {lost}", Apply(stored, new SettingEdit("cards/#1", Reset)));
        Assert.AreEqual($"cards/#1: {lost}", Apply(stored, Set("cards/#1", """{"address":"10.0.0.7/8"}""")));
        Assert.AreEqual($"cards: {lost}", Apply(stored, new SettingEdit("cards", Reset)));
    }

    [TestMethod]
    public void StoredValuesOfAnotherKind()
    {
        Assert.AreEqual("cards/#1: The stored value is not an object with entries. Reset it first.", Apply("""{"cards":5}""", new SettingEdit("cards/#1", Remove)));
        Assert.AreEqual("{}", Apply("""{"cards":5}""", new SettingEdit("cards", Reset)));
        Assert.AreEqual("cards/#1/address: The stored entry is not an object. Reset it first.", Apply("""{"cards":{"#1":5}}""", Set("cards/#1/address", "\"10.0.0.7/8\"")));
        Assert.AreEqual("cards/#1/routes/a/metric: The stored entry has another value there. Reset it first.", Apply("""{"cards":{"#1":{"routes":5}}}""", Set("cards/#1/routes/a/metric", "1")));
    }
}
