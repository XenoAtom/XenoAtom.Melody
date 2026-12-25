// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.JsonRpc.Generated;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A password in the settings of a service: what an author writes, what the build makes of it, and where its text is.</summary>
[TestClass]
public sealed class SecretTests
{
    /// <summary>A text that nothing has by chance.</summary>
    private const string Text = "hunter2-Zq8\"\\ж🔑";

    [TestMethod]
    public void Schema_SaysWhatIsAPasswordAndWhatItBelongsTo()
    {
        using JsonDocument document = ReadSchema();
        JsonElement account = document.RootElement.GetProperty("properties"), network = account.GetProperty("networks").GetProperty("additionalProperties").GetProperty("properties");
        Assert.AreEqual("""{"description":"The password of the account.","type":["string","null"],"default":null,"writeOnly":true,"x-secret":true,"x-belongs-to":["account"]}""", Write(account.GetProperty("password")));
        Assert.AreEqual("""{"description":"The password of the network.","type":["string","null"],"minLength":8,"maxLength":63,"default":null,"writeOnly":true,"x-secret":true,"x-belongs-to":["network-name","security"]}""", Write(network.GetProperty("password")));

        // The same as System reads.
        SettingsSchema schema = SettingsSchema.Parse(document.RootElement);
        SettingMember own = schema.Root.Find("password")!, inEntry = schema.Root.Find("networks")!.Type.Element!.Find("password")!;
        Assert.AreEqual((SettingShape.Secret, SettingShape.Secret), (own.Type.Shape, inEntry.Type.Shape));
        Assert.AreEqual(((int?)8, (int?)63), (inEntry.Type.MinLength, inEntry.Type.MaxLength));
        CollectionAssert.AreEqual(new[] { "account" }, own.BelongsTo);
        CollectionAssert.AreEqual(new[] { "network-name", "security" }, inEntry.BelongsTo);

        static string Write(JsonElement element) => JsonSerializer.Serialize(element);
    }

    [TestMethod]
    public void OnlyReveal_GivesTheText()
    {
        var secret = new Secret(Text);
        Assert.AreEqual(Text, secret.Reveal());
        Assert.IsFalse(secret.IsLost);

        var settings = new LoginSettings { Account = "me", Password = secret, Networks = new() { ["home"] = new LoginNetwork { Name = "home", Password = secret } } };
        string[] shown = [$"{secret}", $"{settings}", $"{settings.Networks["home"]}", JsonSerializer.Serialize(secret, LoginJson.Default.Secret), JsonSerializer.Serialize(settings, LoginJson.Default.LoginSettings)];
        Assert.AreEqual("(secret)", shown[0]);
        Assert.AreEqual("\"(secret)\"", shown[3]);
        foreach (string text in shown)
        {
            Assert.Contains("(secret)", text);
            Assert.DoesNotContain("hunter2", text);
        }
        Assert.AreEqual("(secret)", typeof(Secret).GetCustomAttribute<System.Diagnostics.DebuggerDisplayAttribute>()?.Value);
        Assert.ThrowsExactly<ArgumentException>(() => new Secret(""));
        Assert.ThrowsExactly<ArgumentNullException>(() => new Secret(null!));
    }

    [TestMethod]
    public void NoText_BecomesAPasswordByItself()
    {
        // An author would not see that a text in the source is a password, and the default value of a property would be in the schema.
        Assert.IsFalse(typeof(Secret).GetMethods(BindingFlags.Public | BindingFlags.Static).Any(static method => method.Name is "op_Implicit" or "op_Explicit"));
    }

    /// <summary>This project sees the internal types of the library, and the project of a service does not. There, the compiler silently leaves a converter out that it cannot create, and no password can be read.</summary>
    [TestMethod]
    public void TheProjectOfAService_CanReadAPassword()
    {
        Type converter = typeof(Secret).GetCustomAttribute<JsonConverterAttribute>()!.ConverterType!;
        Assert.IsTrue(converter.IsVisible, $"{converter} is not public.");
        Assert.IsNotNull(converter.GetConstructor(Type.EmptyTypes), $"{converter} has no public constructor without parameters.");
    }

    [TestMethod]
    [DataRow("""{"$secret":true}""", false)]
    [DataRow("""{"$secret":false}""", true)]
    public void PasswordWithoutItsText_SaysSo(string json, bool isLost)
    {
        Secret secret = JsonSerializer.Deserialize(json, LoginJson.Default.Secret)!;
        Assert.AreEqual((isLost, "(secret)"), (secret.IsLost, secret.ToString()));
        string message = Assert.ThrowsExactly<InvalidOperationException>(secret.Reveal).Message;
        Assert.Contains(isLost ? "a person has to set it again" : "only after the start", message);
    }

    [TestMethod]
    [DataRow("\"\"")]
    [DataRow("5")]
    [DataRow("[\"hunter2\"]")]
    [DataRow("{\"text\":\"hunter2\"}")]
    public void WhatIsNoPassword_IsNotRepeated(string json)
    {
        Assert.DoesNotContain("hunter2", Assert.ThrowsExactly<JsonException>(() => JsonSerializer.Deserialize(json, LoginJson.Default.Secret)).ToString());
    }

    [TestMethod]
    public async Task Service_GetsTheTextOnlyAtItsStart()
    {
        LoginSettings.Seen.Clear();
        var settings = new LoginSettings { Account = "me", Password = new Secret(Text), Networks = new() { ["home"] = new LoginNetwork { Name = "home", Password = new Secret("12345678") }, ["guest"] = new LoginNetwork { Name = "guest" } } };
        var output = new List<string>();
        await using TestMachine machine = await TestMachine.StartAsync<LoginService>(new TestMachineOptions { Settings = [settings], Output = line => { lock (output) output.Add(line); } });
        Assert.AreEqual($"{Text} home=12345678 guest=none", await machine.Open<INames>().GetAsync(default));
        await machine.RestartAsync();
        Assert.AreEqual($"{Text} home=12345678 guest=none", await machine.Open<INames>().GetAsync(default));

        // Before each start, the check knows only that there is one.
        CollectionAssert.AreEqual(new[] { "none", "hidden", "none", "hidden" }, LoginSettings.Seen);
        lock (output) Assert.DoesNotContain("hunter2", string.Join('\n', output));
    }

    [TestMethod]
    public async Task Service_KnowsWhenAPasswordIsLost()
    {
        await using TestMachine machine = await TestMachine.StartAsync<LoginService>(new TestMachineOptions { Settings = [new LoginSettings { Account = "me", Password = Secret.Lost }] });
        Assert.AreEqual("lost", await machine.Open<INames>().GetAsync(default));

        var inEntry = new LoginSettings { Networks = new() { ["home"] = new LoginNetwork { Name = "home", Password = Secret.Lost } } };
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<LoginService>(new TestMachineOptions { Settings = [inEntry] }));
        Assert.Contains("networks/home/password: The password is lost. An entry with it does not reach the service.", exception.Message);
    }

    [TestMethod]
    public async Task PasswordThatAMachineRefuses_IsAnErrorWithoutIt()
    {
        var settings = new LoginSettings { Networks = new() { ["home"] = new LoginNetwork { Name = "home", Password = new Secret("hunter2") } } };
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<LoginService>(new TestMachineOptions { Settings = [settings] }));
        Assert.Contains("networks/home/password: This password must have 8 to 63 characters.", exception.Message);
        Assert.DoesNotContain("hunter2", exception.ToString());
    }

    private static JsonDocument ReadSchema() =>
        JsonDocument.Parse(typeof(SecretTests).Assembly.GetCustomAttributes<JsonRpcGeneratedFileAttribute>().Single(static file => file.Path == "sample.login.schema.json").Content);
}

/// <summary>Where the service signs in.</summary>
[MelodySettings("sample.login", SettingRisk.None, Json = typeof(LoginJson))]
internal sealed record LoginSettings : ICheckSettings
{
    /// <summary>Gets what each check has seen of the password.</summary>
    internal static List<string> Seen { get; } = [];

    /// <summary>The name of the account.</summary>
    public string Account { get; init; } = "";

    /// <summary>The password of the account.</summary>
    [BelongsTo(nameof(Account))]
    public Secret? Password { get; init; }

    /// <summary>The networks.</summary>
    [MaxCount(4)]
    public Dictionary<string, LoginNetwork> Networks { get; init; } = [];

    public void Check(SettingProblems problems)
    {
        string seen = "none";
        try
        {
            if (Password is { IsLost: false } password) seen = password.Reveal();
        }
        catch (InvalidOperationException)
        {
            seen = "hidden";
        }
        lock (Seen) Seen.Add(seen);
    }
}

/// <summary>A network.</summary>
internal sealed record LoginNetwork
{
    /// <summary>The name of the network.</summary>
    [JsonPropertyName("network-name")]
    public required string Name { get; init; }

    /// <summary>How the network is protected.</summary>
    public ProbeWay Security { get; init; }

    /// <summary>The password of the network.</summary>
    [StringLength(63, MinimumLength = 8), BelongsTo(nameof(Name), nameof(Security))]
    public Secret? Password { get; init; }
}

[MelodyService("sample.login")]
internal sealed class LoginService(LoginSettings settings) : INames
{
    public Task<string> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult(string.Join(' ', settings.Networks.Select(static network => $"{network.Key}={Describe(network.Value.Password)}").Prepend(Describe(settings.Password))));

    private static string Describe(Secret? secret) => secret is null ? "none" : secret.IsLost ? "lost" : secret.Reveal();
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LoginSettings))]
internal sealed partial class LoginJson : JsonSerializerContext;
