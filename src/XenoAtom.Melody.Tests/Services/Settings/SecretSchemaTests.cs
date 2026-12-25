// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

/// <summary>What a password can be in a schema, and what stands in its place among the values.</summary>
[TestClass]
public sealed class SecretSchemaTests
{
    /// <summary>A text that no message can have by chance.</summary>
    private const string Text = "hunter2-Zq8";

    /// <summary>The marks of the type Secret, as the generator writes them.</summary>
    internal const string Marks = "\"writeOnly\":true,\"x-secret\":true";

    private const string Networks = """
        "networks": {
          "description": "The networks.",
          "type": "object",
          "additionalProperties": {
            "description": "A network.",
            "type": "object",
            "properties": {
              "ssid": { "description": "The name.", "type": "string" },
              "isHidden": { "description": "Whether it hides.", "type": "boolean", "default": false },
              "password": { "description": "The password.", "type": ["string", "null"], "minLength": 8, "maxLength": 63, "default": null, "writeOnly": true, "x-secret": true, "x-belongs-to": ["ssid", "isHidden"] }
            },
            "required": ["ssid"],
            "additionalProperties": false
          },
          "default": {}
        }
        """;

    /// <summary>A group with a password of its own, and with one in each entry.</summary>
    internal static SettingsSchema Schema { get; } = SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group($$"""
        "account": { "description": "The account.", "type": "string", "default": "" },
        "password": { "description": "Its password.", "type": ["string", "null"], "default": null, {{Marks}}, "x-belongs-to": ["account"] },
        {{Networks}}
        """)));

    [TestMethod]
    public void ReadsAPassword()
    {
        SettingMember password = Schema.Root.Find("password")!;
        Assert.AreEqual((SettingShape.Secret, true, null, null), (password.Type.Shape, password.Type.CanBeNull, password.Type.MinLength, password.Type.MaxLength));
        CollectionAssert.AreEqual(new[] { "account" }, password.BelongsTo);
        Assert.AreEqual(JsonValueKind.Null, password.Default!.Value.ValueKind);

        password = Schema.Root.Find("networks")!.Type.Element!.Find("password")!;
        Assert.AreEqual((SettingShape.Secret, true, 8, 63), (password.Type.Shape, password.Type.CanBeNull, password.Type.MinLength, password.Type.MaxLength));
        CollectionAssert.AreEqual(new[] { "ssid", "isHidden" }, password.BelongsTo);
        Assert.IsEmpty(Schema.Root.Find("account")!.BelongsTo);
        CollectionAssert.AreEqual(new[] { false, true, true }, Schema.Root.Members.Select(static member => SettingsSchema.HasSecret(member.Type)).ToArray());
    }

    [TestMethod]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-secret\":true", "null", "'x' has no 'writeOnly'")]
    [DataRow("\"type\":[\"string\",\"null\"],\"writeOnly\":true", "null", "'x' has no 'x-secret'")]
    [DataRow("\"type\":[\"string\",\"null\"],\"writeOnly\":true,\"x-secret\":false", "null", "'x' has a 'writeOnly' or a 'x-secret' that is not true")]
    [DataRow("\"type\":[\"string\",\"null\"],\"writeOnly\":\"true\",\"x-secret\":true", "null", "'x' has a 'writeOnly' or a 'x-secret' that is not true")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-format\":\"IPAddress\"," + Marks, "null", "'x' has 'x-format', which this version of Melody does not know there")]
    [DataRow("\"type\":[\"string\",\"null\"],\"enum\":[\"a\",null],\"x-enum-descriptions\":{\"a\":\"A.\"}," + Marks, "null", "'x' has 'enum', which this version of Melody does not know there")]
    [DataRow("\"type\":[\"string\",\"null\"],\"minLength\":3,\"maxLength\":2," + Marks, "null", "'x' has a minimum length above the maximum")]
    [DataRow("\"type\":\"array\",\"items\":{\"type\":\"string\"," + Marks + "}", "[]", "a value of 'x' is a password, which a list cannot have. Use a dictionary whose entries have one")]
    [DataRow("\"type\":[\"string\",\"null\"]," + Marks, "\"" + Text + "\"", "'x' is a password, so it cannot be required, and its default value can only be null")]
    [DataRow("\"type\":\"string\"," + Marks, "\"" + Text + "\"", "'x' is a password, so it cannot be required, and its default value can only be null")]
    [DataRow("\"type\":\"string\"," + Marks, "null", "'x' is a password, so it cannot be required, and its default value can only be null")]
    [DataRow("\"type\":\"string\",\"x-belongs-to\":[\"y\"]", "\"\"", "'x' has 'x-belongs-to', which this version of Melody does not know there")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":\"y\"," + Marks, "null", "'x' has a 'x-belongs-to' that is not a list of different names")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":[]," + Marks, "null", "'x' has a 'x-belongs-to' that is not a list of different names")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":[1]," + Marks, "null", "'x' has a 'x-belongs-to' that is not a list of different names")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":[\"y\",\"y\"]," + Marks, "null", "'x' has a 'x-belongs-to' that is not a list of different names")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":[\"y\"]," + Marks, "null", "'x' belongs to 'y', which is not beside it")]
    [DataRow("\"type\":[\"string\",\"null\"],\"x-belongs-to\":[\"x\"]," + Marks, "null", "'x' belongs to itself")]
    public void WhatItRefuses(string type, string value, string message)
    {
        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => TestSchemas.One(type, value)).Message);
    }

    private const string Password = "\"p\":{\"description\":\"P.\",\"type\":[\"string\",\"null\"],\"default\":null," + Marks;
    private const string Name = "\"n\":{\"description\":\"N.\",\"type\":\"string\",\"default\":\"\"";
    private const string Other = "\"o\":{\"description\":\"O.\",\"type\":\"string\",\"default\":\"\"";
    private const string Entries = "\"e\":{\"description\":\"E.\",\"type\":\"object\",\"additionalProperties\":{\"description\":\"F.\",\"type\":\"object\",\"properties\":{" + Password + "}},\"additionalProperties\":false},\"default\":{}";
    private const string Replaced = ",\"deprecated\":true,\"x-replaced-by\":";
    private const string OnlyNew = ", and one of them has a password. A person has to enter it again, so only a new setting without this mark is possible";

    [TestMethod]
    [DataRow(Password + ",\"x-belongs-to\":[\"q\"]}," + "\"q\":{\"description\":\"Q.\",\"type\":[\"string\",\"null\"],\"default\":null," + Marks + "}", "'p' belongs to 'q', which is a password too")]
    [DataRow(Password + ",\"x-belongs-to\":[\"e\"]}," + Entries + "}", "'p' belongs to 'e', which has entries")]
    [DataRow(Password + ",\"x-belongs-to\":[\"n\"]}," + Name + Replaced + "\"o\"}," + Other + "}", "'p' belongs to 'n', which is replaced or replaces another one")]
    [DataRow(Password + ",\"x-belongs-to\":[\"o\"]}," + Name + Replaced + "\"o\"}," + Other + "}", "'p' belongs to 'o', which is replaced or replaces another one")]
    [DataRow(Password + Replaced + "\"n\"}," + Name + "}", "'p' is replaced by 'n'" + OnlyNew)]
    [DataRow(Name + Replaced + "\"p\"}," + Password + "}", "'n' is replaced by 'p'" + OnlyNew)]
    [DataRow(Name + Replaced + "\"e\"}," + Entries + "}", "'n' is replaced by 'e'" + OnlyNew)]
    [DataRow(Entries + Replaced + "\"n\"}," + Name + "}", "'e' is replaced by 'n'" + OnlyNew)]
    [DataRow("\"$secret\":{\"description\":\"S.\",\"type\":\"boolean\",\"default\":false}", "the group has the member '$secret'. This name stands for a password")]
    public void WhatItRefusesOfTheGroup(string members, string message)
    {
        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(members)))).Message);
    }

    [TestMethod]
    public void ARequiredPassword_IsRefusedInAnEntryToo()
    {
        string schema = TestSchemas.Group(Networks.Replace("[\"ssid\"]", "[\"ssid\", \"password\"]").Replace("\"maxLength\": 63, \"default\": null,", "\"maxLength\": 63,"));
        Assert.AreEqual("'networks/*/password' is a password, so it cannot be required, and its default value can only be null", Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(schema))).Message);
    }

    /// <summary>Values with something in the place of both passwords.</summary>
    private static string WithPasswords(string password) => "{\"account\":\"me\",\"password\":" + password + ",\"networks\":{\"home\":{\"ssid\":\"a\",\"password\":" + password + "}}}";

    [TestMethod]
    [DataRow("""{"$secret":14}""", """{"$secret":14}""")]
    [DataRow("""{"$secret":true}""", """{"$secret":true}""")]
    [DataRow("""{ "$secret" : false }""", """{"$secret":false}""")]
    [DataRow("null", "null")]
    public void TheChecker_KnowsWhatStandsForAPassword(string value, string expected)
    {
        var problems = new List<SettingProblem>();
        JsonObject values = SettingsChecker.Read(Schema, TestSchemas.Json(WithPasswords(value)), isLayer: true, problems);
        Assert.IsEmpty(problems);
        Assert.AreEqual(WithPasswords(expected), values.ToJsonString());
    }

    [TestMethod]
    [DataRow("\"" + Text + "\"")]
    [DataRow("[\"" + Text + "\"]")]
    [DataRow("{\"$secret\":\"" + Text + "\"}")]
    [DataRow("{\"$secret\":0}")]
    [DataRow("{\"$secret\":-1}")]
    [DataRow("{\"$secret\":1.5}")]
    [DataRow("{\"$secret\":3000000000}")]
    [DataRow("{\"$secret\":null}")]
    [DataRow("{\"$secret\":{\"$secret\":14}}")]
    [DataRow("{\"$secret\":14,\"text\":\"" + Text + "\"}")]
    [DataRow("{\"$Secret\":14}")]
    [DataRow("{\"\\uD83D\":14}")]
    [DataRow("{}")]
    [DataRow("true")]
    [DataRow("14")]
    public void TheChecker_RefusesEverythingElse_WithoutRepeatingIt(string value)
    {
        var problems = new List<SettingProblem>();
        JsonObject values = SettingsChecker.Read(Schema, TestSchemas.Json(WithPasswords(value)), isLayer: true, problems);
        Assert.AreEqual("""{"account":"me"}""", values.ToJsonString());
        CollectionAssert.AreEqual(new[] { "password", "networks/home/password" }, problems.Select(static problem => problem.Path).ToArray());
        foreach (SettingProblem problem in problems) Assert.AreEqual("This is a password. Its text cannot be here: only the method for passwords accepts it, for example with 'melody settings set'.", problem.Text);
    }

    [TestMethod]
    [DataRow("12345678", null)]
    [DataRow("пароль🔑🔑", null)]
    [DataRow("1234567", "This password must have 8 to 63 characters.")]
    [DataRow("1234567890123456789012345678901234567890123456789012345678901234", "This password must have 8 to 63 characters.")]
    [DataRow("", "A password cannot be empty. Set it to null when there is none.")]
    [DataRow("1234\n5678", "A password cannot have a control character.")]
    public void WhichTextsArePossible(string text, string? problem)
    {
        Assert.AreEqual(problem, SettingsChecker.FindSecretProblem(Schema.Root.Find("networks")!.Type.Element!.Find("password")!.Type, text));
    }

    [TestMethod]
    public void WithoutALimit_TheTextStillFitsIntoAMessage()
    {
        SettingNode password = Schema.Root.Find("password")!.Type;

        // An attribute of a test cannot have half of a character.
        foreach (string half in new[] { "1234\ud83d5678", "12345678\ud83d", "\udd1112345678" }) Assert.AreEqual("A password cannot have half of a character.", SettingsChecker.FindSecretProblem(password, half));
        Assert.IsNull(SettingsChecker.FindSecretProblem(password, "a"));
        Assert.IsNull(SettingsChecker.FindSecretProblem(password, new string('a', SettingsChecker.MaxSecretLength)));
        Assert.AreEqual("A password can have at most 1024 characters.", SettingsChecker.FindSecretProblem(password, new string('a', SettingsChecker.MaxSecretLength + 1)));
    }

    [TestMethod]
    public void NoText_SetsAPassword()
    {
        // The command of the PC, the attribute of the image and the kernel command line begin with a text.
        var problems = new List<SettingProblem>();
        Assert.IsNull(SettingsLayers.CreateEdit(Schema, "password", Text, problems));
        Assert.AreEqual("""{"account":"me"}""", SettingsLayers.Assemble(Schema, [("account", "me"), ("password", Text), ("networks/home/ssid", "a"), ("networks/home/password", Text)], problems).ToJsonString());
        CollectionAssert.AreEqual(new[] { "password", "password", "networks/home/password" }, problems.Select(static problem => problem.Path).ToArray());
        foreach (SettingProblem problem in problems) Assert.DoesNotContain(Text, problem.Text);

        Assert.AreEqual("null", SettingsLayers.CreateEdit(Schema, "password", "", problems)!.Value);
        Assert.HasCount(3, problems);
    }

    [TestMethod]
    public void AGroupThatNeedsAQuestionForEachChange_HasNoPassword()
    {
        string schema = TestSchemas.Group(Password + "}").Replace("\"LosesConnection\"", "\"WeakensSecurity\"");
        StringAssert.StartsWith(Assert.ThrowsExactly<InvalidDataException>(() => SettingsSchema.Parse(TestSchemas.Json(schema))).Message, "the group has a password and the risk WeakensSecurity. ");
        Assert.AreEqual(SettingRisk.WeakensSecurity, SettingsSchema.Parse(TestSchemas.Json(TestSchemas.Group(Name + "}").Replace("\"LosesConnection\"", "\"WeakensSecurity\""))).Risk);
    }

    [TestMethod]
    [DataRow("password", "password", null)]
    [DataRow("networks/home/password", "networks/home/password", null)]
    [DataRow("account", null, "This is not a password, so everybody could read it later. Set it as each other setting.")]
    [DataRow("networks/home", null, "This is not a password, so everybody could read it later. Set it as each other setting.")]
    [DataRow("networks/home/ssid", null, "This is not a password, so everybody could read it later. Set it as each other setting.")]
    public void FindsThePassword_ThatAPathNames(string path, string? expected, string? message)
    {
        (string Path, SettingNode Type)? found = SettingsLayers.FindSecret(Schema, path, out string? problem);
        Assert.AreEqual((expected, message), (found?.Path, problem));
        Assert.AreEqual(expected is null ? null : SettingShape.Secret, found?.Type.Shape);
    }

    [TestMethod]
    [DataRow("passwords")]
    [DataRow("password/text")]
    [DataRow("networks/home/psk")]
    [DataRow("")]
    [DataRow("/")]
    public void APathWithoutASetting_HasAProblem(string path)
    {
        Assert.IsNull(SettingsLayers.FindSecret(Schema, path, out string? problem));
        Assert.IsFalse(string.IsNullOrEmpty(problem));
    }

    private const string Present = """{"password":{"$secret":3},"networks":{"home":{"ssid":"a","password":{"$secret":7}},"open":{"ssid":"b"}},"old":{"token":{"$secret":9}}}""";

    [TestMethod]
    [DataRow("""{"password":{"$secret":true}}""", """{"password":{"$secret":3}}""", false, DisplayName = "The mark of a client")]
    [DataRow("""{"password":{"$secret":false}}""", """{"password":{"$secret":3}}""", false, DisplayName = "The mark of a lost one")]
    [DataRow("""{"password":{"$secret":3}}""", """{"password":{"$secret":3}}""", false, DisplayName = "The same number")]
    [DataRow("""{"password":{"$secret":2}}""", """{"password":{"$secret":3}}""", true, DisplayName = "The number of an earlier version")]
    [DataRow("""{"password":null}""", """{"password":null}""", false, DisplayName = "None")]
    [DataRow("""{"networks":{"home":{"ssid":"c","password":{"$secret":true}}}}""", """{"networks":{"home":{"ssid":"c","password":{"$secret":7}}}}""", false, DisplayName = "In an entry")]
    [DataRow("""{"old":{"token":{"$secret":4}}}""", """{"old":{"token":{"$secret":9}}}""", true, DisplayName = "Of another version of the service")]
    [DataRow("""{"older":{"$secret":4}}""", """{"older":{"$secret":4}}""", false, DisplayName = "Of another version of the service, and not there now")]
    public void PutsThePresentNumbers_WhereAPasswordWas(string values, string expected, bool isOther)
    {
        var problems = new List<SettingProblem>();
        JsonObject restored = JsonNode.Parse(values)!.AsObject();
        Assert.AreEqual(isOther, SettingsLayers.RestoreSecrets(Schema, restored, JsonNode.Parse(Present)!.AsObject(), "Nothing is there.", problems));
        Assert.AreEqual(expected, restored.ToJsonString());
        Assert.IsEmpty(problems);
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("false")]
    [DataRow("5")]
    public void WithoutAPresentPassword_ItSaysWhere(string mark)
    {
        var problems = new List<SettingProblem>();
        JsonObject values = JsonNode.Parse("{\"networks\":{\"open\":{\"ssid\":\"b\",\"password\":{\"$secret\":" + mark + "}},\"new\":{\"ssid\":\"d\",\"password\":{\"$secret\":" + mark + "}}}}")!.AsObject();
        Assert.IsFalse(SettingsLayers.RestoreSecrets(Schema, values, JsonNode.Parse(Present)!.AsObject(), "Nothing is there.", problems));
        CollectionAssert.AreEqual(new SettingProblem[] { new("networks/open/password", "Nothing is there."), new("networks/new/password", "Nothing is there.") }, problems);
    }
}
