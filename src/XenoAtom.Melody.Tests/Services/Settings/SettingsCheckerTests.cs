// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class SettingsCheckerTests
{
    private static (string Values, string[] Problems) Read(string json, bool isLayer = false, SettingsSchema? schema = null)
    {
        var problems = new List<SettingProblem>();
        JsonObject values = SettingsChecker.Read(schema ?? TestSchemas.Network, TestSchemas.Json(json), isLayer, problems);
        return (values.ToJsonString().Replace("\\u002B", "+"), [.. problems.Select(static problem => problem.ToString())]);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"nameServers":["10.0.0.1","fd00::1"],"level":"High","retries":10,"delay":0.5,"isQuiet":true,"label":"a"}""")]
    [DataRow("""{"retries":null}""")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{"address":"192.168.1.50/24","gateway":null,"routes":{"a b":{"metric":7},"b":{}}}}}""")]
    [DataRow("""{"label":"\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00\uD83D\uDE00"}""")]
    public void WhatIsRight(string json)
    {
        (string values, string[] problems) = Read(json);

        Assert.IsEmpty(problems);
        Assert.AreEqual(json, values);
    }

    [TestMethod]
    public void OneSpelling()
    {
        (string values, string[] problems) = Read("""{ "nameServers": [ "FD00:0::1" ], "cards": { "52-54-00-AB-CD-EF": { "address": " 10.0.0.1/8 " } } }""");

        Assert.IsEmpty(problems);
        Assert.AreEqual("""{"nameServers":["fd00::1"],"cards":{"52:54:00:ab:cd:ef":{"address":"10.0.0.1/8"}}}""", values);
    }

    [TestMethod]
    [DataRow("""{"other":1}""", "other: There is no such setting.")]
    [DataRow("""{"nameservers":[]}""", "nameservers: There is no such setting.")]
    [DataRow("""{"nameServers":null}""", "nameServers: This must be a list. An empty one is [].")]
    [DataRow("""{"nameServers":"10.0.0.1"}""", "nameServers: This must be a list. An empty one is [].")]
    [DataRow("""{"nameServers":["10.0.0.1","a",1]}""", "nameServers: Value 2 of the list is wrong. This must be an address such as 192.168.1.1 or fd00::1.|nameServers: Value 3 of the list is wrong. This must be a text.")]
    [DataRow("""{"nameServers":["10.0.0.1","10.0.0.2","10.0.0.3","10.0.0.4"]}""", "nameServers: This can have at most 3 values.")]
    [DataRow("""{"level":"high"}""", "level: This must be one of: Low, High.")]
    [DataRow("""{"level":1}""", "level: This must be a text.")]
    [DataRow("""{"level":null}""", "level: This must be a text.")]
    [DataRow("""{"retries":0}""", "retries: This must be a whole number from 1 to 10.")]
    [DataRow("""{"retries":1.5}""", "retries: This must be a whole number from 1 to 10.")]
    [DataRow("""{"retries":"5"}""", "retries: This must be a whole number from 1 to 10.")]
    [DataRow("""{"delay":0.4}""", "delay: This must be a number, at least 0.5.")]
    [DataRow("""{"delay":1e999}""", "delay: This must be a number, at least 0.5.")]
    [DataRow("""{"isQuiet":"true"}""", "isQuiet: This must be true or false.")]
    [DataRow("""{"isQuiet":null}""", "isQuiet: This must be true or false.")]
    [DataRow("""{"label":""}""", "label: This must have 1 to 4 characters.")]
    [DataRow("""{"label":"abcde"}""", "label: This must have 1 to 4 characters.")]
    [DataRow("""{"label":"\uD83D"}""", "label: This must be a text.")]
    [DataRow("""{"\uD83D":1}""", "This has a name that cannot be read.")]
    [DataRow("""{"label":"a","label":"b"}""", "label: This is there twice.")]
    [DataRow("""{"a\u0000b":1}""", "a?b: There is no such setting.")]
    [DataRow("""{"cards":[]}""", "cards: This must be an object with an entry for each key. It cannot be null.")]
    [DataRow("""{"cards":null}""", "cards: This must be an object with an entry for each key. It cannot be null.")]
    [DataRow("""{"cards":{"a":{"address":"10.0.0.1/8"}}}""", "cards/a: The key must be a hardware address such as 52:54:00:12:34:56.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":null}}""", "cards/52:54:00:12:34:56: This must be an object with the members of the entry.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{}}}""", "cards/52:54:00:12:34:56/address: This is missing. Each entry needs it.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{"address":"10.0.0.0/8","mtu":5}}}""", "cards/52:54:00:12:34:56/address: This must be the IPv4 address of a machine with the length of its prefix, such as 192.168.1.50/24.|cards/52:54:00:12:34:56/mtu: An entry has no such member.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{"address":"10.0.0.1/8"},"52-54-00-12-34-56":{"address":"10.0.0.2/8"}}}""", "cards/52:54:00:12:34:56: This is there twice.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{"address":"10.0.0.1/8","routes":{"a=b":{}}}}}""", "cards/52:54:00:12:34:56/routes/a=b: A key has 1 to 64 characters, and no control characters and no '='.")]
    [DataRow("""{"cards":{"52:54:00:12:34:56":{"address":"10.0.0.1/8","routes":{"a/b":{"metric":256}}}}}""", "cards/52:54:00:12:34:56/routes/a~1b/metric: This must be a whole number from 0 to 255.")]
    [DataRow("[]", "The values must be an object.")]
    [DataRow("null", "The values must be an object.")]
    public void WhatIsWrong(string json, string problems)
    {
        (string values, string[] found) = Read(json);

        CollectionAssert.AreEqual(problems.Split('|'), found);
        Assert.IsTrue(values is "{}" or """{"cards":{}}""", values);
    }

    /// <summary>A wrong value costs only itself, and a wrong member its whole entry.</summary>
    [TestMethod]
    public void WhatIsRightStays()
    {
        (string values, string[] problems) = Read("""{"level":"All","label":"a","other":1,"cards":{"52:54:00:12:34:56":{"address":"10.0.0.1/8","gateway":"a"},"52:54:00:00:00:01":{"address":"10.0.0.2/8"}}}""");

        Assert.HasCount(3, problems);
        Assert.AreEqual("""{"label":"a","cards":{"52:54:00:00:00:01":{"address":"10.0.0.2/8"}}}""", values);
    }

    [TestMethod]
    public void HiddenEntriesAndTheirNumber()
    {
        string json = """{"cards":{"52:54:00:12:34:56":null,"52:54:00:00:00:01":{"address":"10.0.0.1/8"},"52:54:00:00:00:02":{"address":"10.0.0.2/8"},"52:54:00:00:00:03":{"address":"10.0.0.3/8"}}}""";

        (string values, string[] problems) = Read(json, isLayer: true);
        Assert.IsEmpty(problems);
        Assert.AreEqual(json, values);

        (values, problems) = Read(json.Replace("\"52:54:00:12:34:56\":null,", ""));
        CollectionAssert.AreEqual(new[] { "cards: This can have at most 2 entries." }, problems);
        Assert.AreEqual("{}", values);
    }

    /// <summary>What counts is the size in a message, where a character can need six bytes.</summary>
    [TestMethod]
    public void Size()
    {
        SettingsSchema schema = TestSchemas.One("\"type\":\"string\"", "\"\"");

        Assert.IsEmpty(Read($$"""{"x":"{{new string('a', SettingsChecker.MaxBytes - 10)}}"}""", schema: schema).Problems);
        CollectionAssert.AreEqual(new[] { "The values have 60008 bytes, and at most 49152 are possible." }, Read($$"""{"x":"{{new string('ü', 10_000)}}"}""", schema: schema).Problems);
    }

    [TestMethod]
    [DataRow("\"type\":\"integer\",\"format\":\"int64\"", "0", "-9223372036854775808 9223372036854775807", "9223372036854775808 1e2 5.0")]
    [DataRow("\"type\":\"integer\",\"format\":\"uint64\"", "0", "0 18446744073709551615", "-1 18446744073709551616")]
    [DataRow("\"type\":\"integer\",\"format\":\"int8\"", "0", "-128 127", "-129 128 99999999999999999999")]
    [DataRow("\"type\":\"integer\",\"format\":\"uint8\"", "0", "0 255", "-1 256")]
    [DataRow("\"type\":\"integer\",\"format\":\"int16\"", "0", "-32768 32767", "-32769 32768")]
    [DataRow("\"type\":\"integer\",\"format\":\"uint16\"", "0", "0 65535", "-1 65536")]
    [DataRow("\"type\":\"integer\",\"format\":\"int32\"", "0", "-2147483648 2147483647", "-2147483649 2147483648")]
    [DataRow("\"type\":\"integer\",\"format\":\"uint32\"", "0", "0 4294967295", "-1 4294967296")]
    [DataRow("\"type\":\"integer\",\"format\":\"int32\",\"minimum\":-5,\"maximum\":5", "0", "-5 5", "-6 6")]
    [DataRow("\"type\":\"number\",\"format\":\"float\"", "0", "0.1 -3.4e38 1e-50", "3.5e38 1e999")]
    [DataRow("\"type\":\"number\",\"format\":\"double\",\"maximum\":1e20", "0", "1e20 -1.7e308", "1.1e20 -1e999")]
    [DataRow("\"type\":\"number\",\"format\":\"decimal\",\"minimum\":0.1", "1", "0.1 79228162514264337593543950335", "0.09 79228162514264337593543950336")]
    public void NumbersFitTheirType(string type, string value, string right, string wrong)
    {
        SettingsSchema schema = TestSchemas.One(type, value);

        foreach (string number in right.Split(' ')) Assert.AreEqual($$"""{"x":{{number}}}""", Read($$"""{"x":{{number}}}""", schema: schema).Values);
        foreach (string number in wrong.Split(' ')) Assert.HasCount(1, Read($$"""{"x":{{number}}}""", schema: schema).Problems, number);
    }

    [TestMethod]
    public void CultureMakesNoDifference()
    {
        CultureInfo old = CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "de-DE", "ar-SA", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                Assert.AreEqual("""{"delay":4.5}""", Read("""{"delay":4.5}""").Values);
                CollectionAssert.AreEqual(new[] { "delay: This must be a number, at least 0.5." }, Read("""{"delay":0.4}""").Problems);
                Assert.IsTrue(SettingText.TryParse(TestSchemas.Network.Root.Find("delay")!.Type, "4.5", out JsonNode? value, out _));
                Assert.AreEqual("4.5", SettingText.Write(value));
                Assert.IsFalse(SettingText.TryParse(TestSchemas.Network.Root.Find("delay")!.Type, "4,5", out _, out _));
                Assert.IsTrue(TextFormats.TryNormalize(TextFormat.HostAndPort, "TIME.IO:123", out string host));
                Assert.AreEqual("time.io:123", host);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = old;
        }
    }

    [TestMethod]
    [DataRow("nameServers", "10.0.0.1, fd00::1", """["10.0.0.1","fd00::1"]""", "10.0.0.1,fd00::1")]
    [DataRow("nameServers", "", "[]", "")]
    [DataRow("nameServers", " ", "[]", "")]
    [DataRow("nameServers", "[fd00::1]:123", """["[fd00::1]:123"]""", "[fd00::1]:123")]
    [DataRow("level", "High", "\"High\"", "High")]
    [DataRow("retries", "7", "7", "7")]
    [DataRow("retries", " +7 ", "7", "7")]
    [DataRow("retries", "", "null", "")]
    [DataRow("delay", "1e2", "100", "100")]
    [DataRow("isQuiet", "true", "true", "true")]
    [DataRow("label", " a,b ", "\" a,b \"", " a,b ")]
    [DataRow("label", "", "\"\"", "")]
    public void TextOfAPerson(string name, string text, string json, string written)
    {
        Assert.IsTrue(SettingText.TryParse(TestSchemas.Network.Root.Find(name)!.Type, text, out JsonNode? value, out string? problem), problem);
        Assert.AreEqual(json, value?.ToJsonString() ?? "null");
        Assert.AreEqual(written, SettingText.Write(value));
    }

    [TestMethod]
    [DataRow("nameServers", "10.0.0.1,,10.0.0.2", "The list has an empty value.")]
    [DataRow("nameServers", ",", "The list has an empty value.")]
    [DataRow("retries", "7.5", "This must be a whole number such as 42.")]
    [DataRow("retries", "1_000", "This must be a whole number such as 42.")]
    [DataRow("delay", "1,000", "This must be a number such as 4.5, with a point.")]
    [DataRow("delay", "NaN", "This must be a number such as 4.5, with a point.")]
    [DataRow("delay", "", "This must be a number such as 4.5, with a point.")]
    [DataRow("isQuiet", "True", "This must be true or false.")]
    [DataRow("isQuiet", "1", "This must be true or false.")]
    [DataRow("cards", "", "This has entries. Set a member of one of them, with its key in the path.")]
    public void WrongTextOfAPerson(string name, string text, string expected)
    {
        Assert.IsFalse(SettingText.TryParse(TestSchemas.Network.Root.Find(name)!.Type, text, out _, out string? problem));
        Assert.AreEqual(expected, problem);
    }

    /// <summary>What looks like another list is written in JSON.</summary>
    [TestMethod]
    [DataRow("""["a","b,c"]""")]
    [DataRow("""["a",""]""")]
    [DataRow("""[" a"]""")]
    [DataRow("""{"a":1}""")]
    public void WhatHasNoText(string json) => Assert.AreEqual(json, SettingText.Write(JsonNode.Parse(json)));

    [TestMethod]
    public void EntryHasNoText()
    {
        Assert.IsFalse(SettingText.TryParse(TestSchemas.Network.Root.Find("cards")!.Type.Element!, "a", out _, out string? problem));
        Assert.AreEqual("This is an entry with several members. Set one of them: address, gateway, routes.", problem);
    }
}
