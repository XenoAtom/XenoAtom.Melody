// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>What the page can change, and the way from the text of a field to a value and back.</summary>
[TestClass]
public sealed class SettingEditorTests
{
    private static readonly SettingsSchema s_schema = Samples.ParseSchema();

    [TestMethod]
    [DataRow("isOn", new[] { "true" }, null)]
    [DataRow("mode", new[] { "Fast" }, null)]
    [DataRow("count", new[] { "4" }, null)]
    [DataRow("zone", new[] { "" }, "null")]
    [DataRow("servers", new[] { "a.example", "b.example", "" }, null)]
    public void PresentValue_IsInTheFields_AndComesBack(string name, string[] texts, string? value)
    {
        SettingMember setting = Find(name);
        CollectionAssert.AreEqual(texts, SettingEditor.GetTexts(setting, Samples.State));
        Assert.IsNull(SettingEditor.FindProblem(setting, texts, out SettingEdit? edit));
        Assert.AreEqual(new SettingEdit(name, SettingEditKind.Set, value ?? Samples.State.Values.Single(item => item.Path == name).Value), edit);
    }

    [TestMethod]
    [DataRow("count", new[] { "10" }, "10")]
    [DataRow("isOn", new[] { "false" }, "false")]
    [DataRow("mode", new[] { "Slow" }, "\"Slow\"")]
    [DataRow("zone", new[] { "Europe/Paris" }, "\"Europe/Paris\"")]
    [DataRow("zone", new[] { "null" }, "\"null\"")]
    [DataRow("servers", new[] { "", "", "c" }, "[\"c\"]")]
    [DataRow("servers", new[] { "" }, "[]")]
    public void Text_BecomesAValue(string name, string[] texts, string value)
    {
        Assert.IsNull(SettingEditor.FindProblem(Find(name), texts, out SettingEdit? edit));
        Assert.AreEqual(new SettingEdit(name, SettingEditKind.Set, value), edit);
    }

    /// <summary>The person learns it in the editor, at the field with the problem. System is not asked.</summary>
    [TestMethod]
    [DataRow("count", new[] { "" }, 0)]
    [DataRow("count", new[] { "11" }, 0)]
    [DataRow("count", new[] { "4.5" }, 0)]
    [DataRow("count", new[] { "many" }, 0)]
    [DataRow("mode", new[] { "" }, 0)]
    [DataRow("mode", new[] { "slow" }, 0)]
    [DataRow("zone", new[] { "A zone with a long name" }, 0)]
    [DataRow("servers", new[] { "a", "b", "c", "d" }, 0)]
    public void WrongText_HasAProblem(string name, string[] texts, int field)
    {
        (int Field, string Text)? problem = SettingEditor.FindProblem(Find(name), texts, out SettingEdit? edit);
        Assert.IsNull(edit);
        Assert.AreEqual(field, problem?.Field);
        Assert.IsGreaterThan(5, problem!.Value.Text.Length);
    }

    /// <summary>The numbers are those of JSON, whatever the culture of the computer is.</summary>
    [TestMethod]
    public void Culture_DoesNotCount()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Assert.IsNotNull(SettingEditor.FindProblem(Find("count"), ["4,0"], out _));
            CollectionAssert.AreEqual((string[])["4"], SettingEditor.GetTexts(Find("count"), Samples.State));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [TestMethod]
    public void List_HasOneEmptyFieldForAnotherValue()
    {
        SettingNode servers = Find("servers").Type; // Three at most.
        CollectionAssert.AreEqual((string[])[""], SettingEditor.AddEmptyField(servers, []));
        CollectionAssert.AreEqual((string[])["a", ""], SettingEditor.AddEmptyField(servers, ["a"]));
        CollectionAssert.AreEqual((string[])["", ""], SettingEditor.AddEmptyField(servers, ["", ""]));
        CollectionAssert.AreEqual((string[])["a", "b", "c"], SettingEditor.AddEmptyField(servers, ["a", "b", "c"]));
        CollectionAssert.AreEqual((string[])["a"], SettingEditor.AddEmptyField(Find("zone").Type, ["a"]));
    }

    [TestMethod]
    public void Choices_AreThoseOfTheService()
    {
        CollectionAssert.AreEqual((string[])["true", "false"], SettingEditor.GetChoices(Find("isOn").Type).Select(static choice => choice.Name).ToArray());
        CollectionAssert.AreEqual((string[])["Fast", "Slow"], SettingEditor.GetChoices(Find("mode").Type).Select(static choice => choice.Name).ToArray());
        string schema = Samples.Schema.Replace("\"type\": \"string\", \"enum\": [\"Fast\", \"Slow\"]", "\"type\": [\"string\", \"null\"], \"enum\": [\"Fast\", \"Slow\", null]", StringComparison.Ordinal);
        SettingMember optional = Samples.ParseSchema(schema).Root.Find("mode")!;
        CollectionAssert.AreEqual((string[])["", "Fast", "Slow"], SettingEditor.GetChoices(optional.Type).Select(static choice => choice.Name).ToArray());
        Assert.IsNull(SettingEditor.FindProblem(optional, [""], out SettingEdit? edit));
        Assert.AreEqual("null", edit!.Value);
        foreach (string name in (string[])["count", "zone", "servers", "password"]) Assert.IsEmpty(SettingEditor.GetChoices(Find(name).Type));
    }

    /// <summary>Nobody types something that System would refuse whatever it is.</summary>
    [TestMethod]
    public void SettingWithoutAnEditor_SaysWhy()
    {
        SettingsState state = Samples.State;
        foreach (string name in (string[])["isOn", "mode", "count", "zone", "servers", "password"]) Assert.IsNull(FindObstacle(name, state), name);
        Assert.Contains("This page cannot change entries.", FindObstacle("cards", state)!);
        Assert.Contains("'servers' replaces this setting.", FindObstacle("server", state)!);
        Assert.Contains("The kernel command line sets this", FindObstacle("count", state with { Values = [new("count", "4", "command-line")] })!);
        Assert.Contains("an empty value", FindObstacle("servers", state with { Values = [new("servers", """["a",""]""", "machine")] })!);
        Assert.AreEqual("The service runs as a PC wants.", FindObstacle("password", state with { NoPasswords = "The service runs as a PC wants." }));
        Assert.IsNull(FindObstacle("count", state with { NoPasswords = "The service runs as a PC wants." }));
        Assert.Contains("The diagnostics of .NET are open for this page", SettingEditor.FindObstacle(Find("password"), s_schema, state, isObserved: true)!);
        Assert.IsNull(SettingEditor.FindObstacle(Find("count"), s_schema, state, isObserved: true));

        // System changes this only together with the password, also with a lost one.
        const string Password = "The password 'password' belongs to this. Reset the password first, change this, and then set the password again.";
        Assert.AreEqual(Password, FindObstacle("account", state));
        Assert.AreEqual(Password, FindObstacle("account", state with { Overrides = """{"password":{"$secret":false}}""" }));
        foreach (string overrides in (string[])["{}", """{"account":"me","password":null}"""]) Assert.IsNull(FindObstacle("account", state with { Overrides = overrides }));

        static string? FindObstacle(string name, SettingsState state) => SettingEditor.FindObstacle(Find(name), s_schema, state, isObserved: false);
    }

    [TestMethod]
    public void PasswordNeedsAnAccountThatTheMachineCanSave()
    {
        SettingMember password = Find("password");
        SettingsState state = Samples.State with { Values = [new("account", "\"boot\"", "command-line")] };
        Assert.Contains("kernel command line", SettingEditor.FindObstacle(password, s_schema, state, isObserved: false)!);
        Assert.IsNotNull(SettingEditor.FindObstacle(password, s_schema, state with { Values = [] }, isObserved: false));
        Assert.IsNull(SettingEditor.FindObstacle(password, s_schema, state with { Values = [new("account", "null", "default")] }, isObserved: false));
    }

    [TestMethod]
    public void Editor_CannotReuseFieldsOfADifferentType()
    {
        Assert.IsNotNull(SettingEditor.FindProblem(Find("count"), ["3", "7"], out SettingEdit? edit));
        Assert.IsNull(edit);
        var page = new EditPage("test.all", "mode", SettingShape.Secret) { Schema = s_schema, State = Samples.State, Texts = [] };
        Assert.IsNull(page.Before, "An old password editor has no public fields. It cannot change a choice.");
        Assert.IsNull((page with { Name = "password", Shape = SettingShape.Text, Texts = ["old"] }).Before, "An old text editor cannot become a password editor.");
    }

    [TestMethod]
    [DataRow("\"minLength\": 1025")]
    [DataRow("\"maxLength\": 0")]
    public void ImpossiblePasswordLength_IsKnownBeforeTyping(string length)
    {
        SettingsSchema schema = Samples.ParseSchema(Samples.Schema.Replace("\"minLength\": 4", length, StringComparison.Ordinal));
        Assert.IsNotNull(SettingEditor.FindObstacle(schema.Root.Find("password")!, schema, Samples.State, isObserved: false));
    }

    [TestMethod]
    public void EmptyText_IsNotSilentlyTurnedIntoNull()
    {
        SettingsState state = Samples.State with { Values = [new("zone", "\"\"", "machine")] };
        Assert.IsNotNull(SettingEditor.FindObstacle(Find("zone"), s_schema, state));
    }

    [TestMethod]
    public void GroupWithoutAnEditor_SaysWhy()
    {
        var page = new GroupPage("test.all") { Schema = s_schema, State = Samples.State };
        Assert.IsNull(SettingEditor.FindObstacle(page));
        Assert.Contains("can make the machine less safe", SettingEditor.FindObstacle(page with { Schema = Samples.ParseSchema(Samples.RiskySchema) })!);
        Assert.Contains("does not know everything", SettingEditor.FindObstacle(page with { Schema = null })!);
        Assert.AreEqual("", SettingEditor.FindObstacle(page with { State = Samples.State with { IsReadOnly = true } }), "The notice of System is on the page.");
        Assert.AreEqual("", SettingEditor.FindObstacle(page with { State = null }));
    }

    [TestMethod]
    public void Reset_NeedsSomethingThatTheMachineSets()
    {
        Assert.IsTrue(SettingEditor.IsSet(Find("count"), Samples.State));
        Assert.IsTrue(SettingEditor.IsSet(Find("password"), Samples.State));
        Assert.IsFalse(SettingEditor.IsSet(Find("mode"), Samples.State));
        Assert.IsTrue(SettingEditor.IsSet(Find("mode"), Samples.State with { Overrides = """{"mode":"Quick"}""" }), "A value that does not count can go away too.");
    }

    [TestMethod]
    public void OversizedPassword_IsNeverSilentlyShortened()
    {
        var input = new PasswordInput();
        input.Add(Samples.State, 0, new string('a', SettingsChecker.MaxSecretLength * 3));
        for (int i = 0; i <= SettingsChecker.MaxSecretLength; i++) input.RemoveLast(0);
        input.Add(Samples.State, 1, new string('a', SettingsChecker.MaxSecretLength));
        Assert.IsNotNull(input.FindProblem(Find("password").Type, Samples.State));
        input.Clear();
        Assert.IsFalse(input.HasText);
    }

    [TestMethod]
    public void Password_IsTheSameTwice()
    {
        SettingNode type = Find("password").Type;
        var input = new PasswordInput();
        Assert.IsFalse(input.HasText);
        Assert.AreEqual("There is no password yet. Type it twice.", input.FindProblem(type, Samples.State));
        Type(input, 0, "s3cret \U0001F600");
        Assert.IsTrue(input.HasText);
        Assert.Contains("not the same", input.FindProblem(type, Samples.State)!);
        Type(input, 1, "s3cret \U0001F600x");
        Assert.Contains("not the same", input.FindProblem(type, Samples.State)!);
        input.RemoveLast(1);
        Assert.IsNull(input.FindProblem(type, Samples.State));
        input.RemoveLast(0);
        input.RemoveLast(1); // Both halves of the character.
        Assert.IsNull(input.FindProblem(type, Samples.State));
        Assert.AreEqual("s3cret ", input.Take());
        Assert.IsFalse(input.HasText);
        input.RemoveLast(0);
        Assert.IsFalse(input.HasText);
    }

    [TestMethod]
    [DataRow("abc")]
    [DataRow("s3cret-far-too-long")]
    public void WrongPassword_IsNotInTheProblem(string text)
    {
        if (text.Length > 3) text = string.Concat(Enumerable.Repeat(text, SettingsChecker.MaxSecretLength / text.Length + 1));
        var input = new PasswordInput();
        for (int field = 0; field < PasswordInput.Fields; field++) Type(input, field, text);
        string? problem = input.FindProblem(Find("password").Type, Samples.State);
        Assert.IsNotNull(problem);
        Assert.DoesNotContain(text, problem);
        input.Clear();
        Assert.IsFalse(input.HasText);
    }

    /// <summary>The first character decides for which settings the password is. The same values from another message are other settings.</summary>
    [TestMethod]
    public void Password_IsOnlyForTheSettingsOfItsFirstCharacter()
    {
        SettingNode type = Find("password").Type;
        SettingsState later = Samples.State with { };
        var input = new PasswordInput();
        Type(input, 0, "s3cret");
        input.Add(later, 1, "s3cret");
        Assert.IsNull(input.FindProblem(type, Samples.State));
        Assert.AreEqual(PasswordInput.OtherSettings, input.FindProblem(type, later));
        input.Clear();
        for (int field = 0; field < PasswordInput.Fields; field++) input.Add(later, field, "s3cret");
        Assert.IsNull(input.FindProblem(type, later));
        Assert.AreEqual(PasswordInput.OtherSettings, input.FindProblem(type, Samples.State));
    }

    private static void Type(PasswordInput input, int field, string text)
    {
        foreach (System.Text.Rune rune in text.EnumerateRunes()) input.Add(Samples.State, field, rune.ToString());
    }

    private static SettingMember Find(string name) => s_schema.Root.Find(name)!;
}
