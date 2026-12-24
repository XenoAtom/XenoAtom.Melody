// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.JsonRpc.Generated;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>What an author writes for a group of settings, and what the build makes of it.</summary>
[TestClass]
public sealed class SettingsTests
{
    [TestMethod]
    public void Record_HasASchemaThatSystemCanRead()
    {
        SettingsSchema schema = ReadSchema("sample.probe.cards");

        Assert.AreEqual("sample.probe.cards", schema.Name);
        Assert.AreEqual("How the probe reaches its networks.", schema.Description);
        Assert.AreEqual(SettingRisk.LosesConnection, schema.Risk);
        CollectionAssert.AreEqual(new[] { "nameServers", "cards", "zone", "way", "tries" }, schema.Root.Members.Select(static member => member.Name).ToArray());

        SettingNode servers = schema.Root.Find("nameServers")!.Type;
        Assert.AreEqual((SettingShape.List, 3), (servers.Shape, servers.MaxCount));
        Assert.AreEqual((SettingShape.Text, TextFormat.IPAddress), (servers.Element!.Shape, servers.Element.Format));

        SettingNode cards = schema.Root.Find("cards")!.Type;
        Assert.AreEqual((SettingShape.Dictionary, 8, TextFormat.HardwareAddress), (cards.Shape, cards.MaxCount, cards.KeyFormat));
        Assert.IsTrue(cards.Element!.Find("address")!.IsRequired);
        Assert.AreEqual(TextFormat.IPv4Prefix, cards.Element.Find("address")!.Type.Format);

        SettingNode zone = schema.Root.Find("zone")!.Type;
        Assert.AreEqual((SettingShape.Text, TextFormat.TimeZone, true), (zone.Shape, zone.Format, zone.CanBeNull));
        CollectionAssert.AreEqual(new[] { new SettingChoice("Copy", "Through memory."), new SettingChoice("Direct", "Without a copy.") }, schema.Root.Find("way")!.Type.Choices);
        Assert.AreEqual((1, 9), (schema.Root.Find("tries")!.Type.Minimum!.Value.GetInt32(), schema.Root.Find("tries")!.Type.Maximum!.Value.GetInt32()));
        Assert.AreEqual(3, schema.Root.Find("tries")!.Default!.Value.GetInt32());
    }

    [TestMethod]
    public void Risk_IsAlsoThereWhenNothingCanBreak() => Assert.AreEqual(SettingRisk.None, ReadSchema("sample.probe").Risk);

    [TestMethod]
    [DataRow(TextFormat.IPAddress)]
    [DataRow(TextFormat.HostAndPort)]
    public void Attributes_HaveWhatTheyWereGiven(TextFormat format)
    {
        Assert.AreEqual(format, new TextFormatAttribute(format).Format);
        Assert.AreEqual(format, new KeyFormatAttribute(format).Format);
        var settings = new MelodySettingsAttribute("sample.probe", SettingRisk.LosesScreen);
        Assert.AreEqual(("sample.probe", SettingRisk.LosesScreen), (settings.Name, settings.Risk));
    }

    [TestMethod]
    public void Problems_KeepTheirPlace()
    {
        var problems = new SettingProblems();
        problems.Add("The group is wrong.");
        problems.Add("This is not a usable router.", "cards", "a/b~c", "gateway");

        Assert.AreEqual(2, problems.Count);
        CollectionAssert.AreEqual(new[] { new SettingProblem(string.Empty, "The group is wrong."), new SettingProblem("cards/a~1b~0c/gateway", "This is not a usable router.") }, problems.ToArray());
    }

    [TestMethod]
    public void Problems_RefuseWhatCannotBeAPath()
    {
        var problems = new SettingProblems();

        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "cards", string.Empty));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "a=b"));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "cards", null!));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "a", "b", "c", "d", "e", "f"));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add(" "));
        Assert.AreEqual(0, problems.Count);
    }

    [TestMethod]
    public void Problems_FitIntoOneMessage()
    {
        var problems = new SettingProblems();
        for (int i = 0; i < 2 * SettingProblems.MaxCount; i++) problems.Add(new string('\u4e00', 1000), [.. Enumerable.Repeat(new string('\u4e00', SettingPath.MaxNameLength), 5)]);

        SettingProblem[] kept = problems.ToArray();
        Assert.HasCount(SettingProblems.MaxCount, kept);
        Assert.IsTrue(Array.TrueForAll(kept, static problem => problem.Text.Length == SettingProblems.MaxTextLength));

        // A message has at most 64 KiB, and the serializer writes each of these characters as an escape of six.
        string json = JsonSerializer.Serialize(kept, SettingsTestsJson.Default.SettingProblemArray);
        Assert.Contains("\\u4E00", json);
        Assert.IsLessThan(60 * 1024, json.Length);
    }

    [TestMethod]
    public void ProblemText_IsOneLineThatCanBeWritten()
    {
        var problems = new SettingProblems();
        problems.Add("One\nline\t\u001b[31m");
        problems.Add("\ud83d\ude00 \ud83d \ude00");
        problems.Add(new string('a', SettingProblems.MaxTextLength - 1) + "\ud83d\ude00");

        string[] texts = [.. problems.ToArray().Select(static problem => problem.Text)];
        Assert.AreEqual("One line  [31m", texts[0]);
        Assert.AreEqual("\ud83d\ude00 ? ?", texts[1]);
        Assert.AreEqual(new string('a', SettingProblems.MaxTextLength - 1) + "?", texts[2]);
    }

    /// <summary>Reads what the source generator has written for a record of this project.</summary>
    private static SettingsSchema ReadSchema(string name)
    {
        JsonRpcGeneratedFileAttribute file = typeof(SettingsTests).Assembly.GetCustomAttributes<JsonRpcGeneratedFileAttribute>().Single(file => file.Path == $"{name}.schema.json");
        using JsonDocument document = JsonDocument.Parse(file.Content);
        return SettingsSchema.Parse(document.RootElement);
    }
}

/// <summary>How the probe reaches its networks.</summary>
[MelodySettings("sample.probe.cards", SettingRisk.LosesConnection, Json = typeof(SettingsTestsJson))]
internal sealed record ProbeCards
{
    /// <summary>The name servers.</summary>
    [MaxCount(3), TextFormat(TextFormat.IPAddress)]
    public string[] NameServers { get; init; } = [];

    /// <summary>The cards by their hardware address.</summary>
    [MaxCount(8), KeyFormat(TextFormat.HardwareAddress)]
    public Dictionary<string, ProbeCard> Cards { get; init; } = [];

    /// <summary>The time zone, or none.</summary>
    [TextFormat(TextFormat.TimeZone)]
    public string? Zone { get; init; }

    /// <summary>How the frames travel.</summary>
    public ProbeWay Way { get; init; }

    /// <summary>How often the probe tries.</summary>
    [Range(1, 9)]
    public int Tries { get; init; } = 3;
}

/// <summary>The fixed address of a card.</summary>
internal sealed record ProbeCard
{
    /// <summary>The address.</summary>
    [TextFormat(TextFormat.IPv4Prefix)]
    public required string Address { get; init; }
}

internal enum ProbeWay
{
    /// <summary>Through memory.</summary>
    Copy,

    /// <summary>Without a copy.</summary>
    Direct,
}

/// <summary>What the probe says.</summary>
[MelodySettings("sample.probe", SettingRisk.None, Json = typeof(SettingsTestsJson))]
internal sealed record ProbeSettings
{
    /// <summary>The greeting.</summary>
    [StringLength(20)]
    public string Greeting { get; init; } = "Hello";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProbeCards))]
[JsonSerializable(typeof(ProbeSettings))]
[JsonSerializable(typeof(SettingProblem[]))]
internal sealed partial class SettingsTestsJson : JsonSerializerContext;
