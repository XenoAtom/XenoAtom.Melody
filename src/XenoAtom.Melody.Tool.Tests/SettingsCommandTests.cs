// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The commands <c>melody settings</c>: what a person sees, and which questions only a person can answer.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and the folder of the user is an environment variable.
public sealed class SettingsCommandTests
{
    private const string Network = FakeSettings.Network, Display = FakeSettings.Display, Card = "cards/52:54:00:12:34:56";

    private static readonly SettingValue[]
        s_before = [new("nameServers", """["10.0.2.3"]""", "image"), new("retries", "3", "default"), new($"{Card}/address", "\"10.0.2.15/24\"", "image")],
        s_tried = [new("nameServers", """["10.0.2.4","10.0.2.5"]""", "machine"), new("retries", "3", "default")];

    [TestMethod]
    public async Task Groups_AndTheirValues_AreShown()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"^GROUP +RISK +DESCRIPTION\nmelody\.display +LosesScreen +The screen\.\nmelody\.network +LosesConnection +The network\.\nmelody\.time +The time\.\n", output);

        home.Settings.Values = (s_before, s_tried);
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "get", Network]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex($"""
            ^melody\.network: version 12 of this machine\.

            SETTING +VALUE +FROM +DESCRIPTION
            nameServers +10\.0\.2\.3 +image +The name servers\.
            retries +3 +default +How often it tries\.
            {Card}/address +10\.0\.2\.15/24 +image +Its address\.$
            """.ReplaceLineEndings("\n"), output);

        home.Settings.More = new SettingsState("", 0, "", """{"cards":{"52:54:00:00:00:01":null},"other":{"x":null}}""", [], [new("retries", "It must be 10 at most."), new("", "The file is damaged.")],
            new SettingsTrial("melody.devlink", "laptop", "It is\u001b[2J new", 42), "Nothing can be changed now.");
        (_, output, _) = await ToolHome.RunAsync(["settings", "get", Network]);
        Assert.Contains("laptop tries other settings now, and these are them. They go back in 42 seconds at most when they are not confirmed.\n  The reason in the words of laptop: \"It is new\"\n", output);
        Assert.Contains("\nThis machine has removed: cards/52:54:00:00:00:01.\n", output);
        Assert.EndsWith("This does not count:\n  retries: It must be 10 at most.\n  The file is damaged.\n\nNothing can be changed now.", output);

        (_, output, _) = await ToolHome.RunAsync(["settings", "get", Network, "--json"]);
        JsonElement view = JsonElement.Parse(output);
        Assert.AreEqual("The name servers.", view.GetProperty("schema").GetProperty("properties").GetProperty("nameServers").GetProperty("description").GetString());
        Assert.AreEqual((12, "1-1"), (view.GetProperty("state").GetProperty("revision").GetInt32(), view.GetProperty("state").GetProperty("view").GetString()));

        (exitCode, _, string error) = await ToolHome.RunAsync(["settings", "get", "test.other"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("There is no group 'test.other'.\n'melody settings' lists the groups", error);
    }

    [TestMethod]
    public async Task AnOldSetting_LeadsToTheNewOne()
    {
        const string overrides = """{"adapters":{"52:54:00:12:34:56":{"ip":"10.0.2.15"},"52:54:00:00:00:01":null}}""", notice = "'cards' replaces 'adapters', which this machine sets, and has the converted value.";
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Values = ([new($"{Card}/address", "\"10.0.2.15/24\"", "machine")], []);
        home.Settings.More = new SettingsState("", 0, "", overrides, [], [], Notice: notice);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "get", Network]);
        Assert.AreEqual(0, exitCode);
        Assert.EndsWith($"\n\nSaved on this machine: {overrides}\n\n{notice}", output);

        (exitCode, output, error) = await ToolHome.RunAsync(["settings", "set", Network, "adapters/52:54:00:12:34:56/ip=10.0.2.16"]);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.StartsWith("Nothing was changed.\nadapters/52:54:00:12:34:56/ip: 'cards' replaces this setting. Change 'cards' instead.", error);
        Assert.IsEmpty(home.Settings.Requests);
    }

    /// <summary>The old way to change a setting has no way back, so nothing uses it in place of the new one.</summary>
    [TestMethod]
    public async Task AnOlderMachine_HasNoSettings()
    {
        var services = new EarlierServices();
        await using ToolHome home = await ToolHome.StartAsync(earlier: services);
        foreach (string[] arguments in (string[][])[[], ["get", Network], ["set", Network, "retries=4"], ["undo", Network], ["history", Network], ["proposals"]])
        {
            (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", .. arguments]);
            Assert.AreEqual((1, ""), (exitCode, output));
            Assert.StartsWith("The version of Melody on test-vm has no melody.settings, so this version of 'melody' can neither show nor change its settings.\nInstall a newer image on it: 'melody update <folder> --device test-vm'.", error);
        }
        foreach (string answer in new[] { "allow", "refuse" })
        {
            (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", answer, "1"], "y\n", isTerminal: true);
            Assert.AreEqual(1, exitCode);
            Assert.Contains("has no melody.settings", error);
        }
        Assert.AreEqual(0, services.Changes);
    }

    [TestMethod]
    public async Task SeveralValues_AreOneChange()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Values = (s_before, s_tried);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Network, "nameServers=10.0.2.4, 10.0.2.5", "cards/52-54-00-12-34-56/address=10.0.2.50/24", "--reason", "Two servers"]);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual($"""
            The change of melody.network is saved, as version 13. This is different now:
              nameServers is '10.0.2.4,10.0.2.5', from: machine.
              {Card}/address is gone.
            This PC reaches the machine at 127.0.0.1 with it.
            """.ReplaceLineEndings("\n"), output);
        Assert.AreEqual("  checking\n  starting\n  confirming", error);
        SettingsRequest request = home.Settings.Requests.Single();
        Assert.AreEqual((Network, "1-1", "Two servers"), (request.Group, request.View, request.Reason));
        Assert.AreSequenceEqual([new SettingEdit("nameServers", SettingEditKind.Set, """["10.0.2.4","10.0.2.5"]"""), new SettingEdit($"{Card}/address", SettingEditKind.Set, "\"10.0.2.50/24\"")], request.Edits);
    }

    [TestMethod]
    public async Task AWrongChange_ChangesNothing()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Network, "nameServers", "retries=often", "color=red", "nameServers=10.0.2.4"]);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.StartsWith("Nothing was changed.\nnameServers: This has no value.", error);
        Assert.Contains("\nretries: This must be a whole number such as 42.\ncolor: ", error);
        Assert.IsEmpty(home.Settings.Requests);

        // What only the machine knows.
        home.Settings.Answer = static _ => Task.FromResult<SettingProblem[]>([new("nameServers", "The service does not like this.")]);
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "set", Network, "nameServers=10.0.2.4"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("Nothing was changed.\n  nameServers: The service does not like this.\n", output);

        foreach ((int code, string nextStep) in ((int, string)[])[(SettingsErrorCodes.Busy, "Do it again when this has ended."), (SettingsErrorCodes.OldRevision, "Look at what counts now"), (SettingsErrorCodes.Hidden, "melody.set")])
        {
            home.Settings.Answer = _ => throw new JsonRpcException(code, "It is not possible.");
            (exitCode, _, error) = await ToolHome.RunAsync(["settings", "reset", Network, "nameServers"]);
            Assert.AreEqual(1, exitCode);
            Assert.StartsWith("It is not possible.\nNothing was changed.", error);
            Assert.Contains(nextStep, error);
        }
    }

    private const string First = "first-7c1e =,", Second = "second-93ab";

    [TestMethod]
    public async Task APassword_IsAskedTwice_AndNeverShown()
    {
        SettingValue[] values = [new("password", """{"$secret":true}""", "machine"), new("networks/home/password", """{"$secret":true}""", "machine")];
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Values = (values[..1], values);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Network, "password", "retries=4", "networks/home/password", "--reason", "A test"], $"{First}\n{First}\n{Second}\n{Second}\n", isTerminal: true);
        Assert.AreEqual(0, exitCode);
        Assert.AreSequenceEqual([new("password", First), new("networks/home/password", Second)], home.Settings.Passwords);
        SettingsRequest request = home.Settings.Requests.Single();
        Assert.AreEqual((Network, "A test"), (request.Group, request.Reason));
        Assert.AreSequenceEqual([new SettingEdit("retries", SettingEditKind.Set, "4")], request.Edits);

        // The machine cannot tell that the first one is another password now.
        Assert.AreEqual($"""
            The change of melody.network is saved, as version 13. This is different now:
              password is the new password, from: machine.
              networks/home/password is the new password, from: machine.
            This PC reaches the machine at 127.0.0.1 with it.
            """.ReplaceLineEndings("\n"), output);
        Assert.StartsWith($"""
            test-vm saves a password on its disk, which is not encrypted: whoever takes the disk can read it. Melody shows it to nobody, also not to you.
            password, which the terminal does not show:{" "}
            The same again:{" "}
            networks/home/password, which the terminal does not show:{" "}
            The same again:{" "}

            """.ReplaceLineEndings("\n"), error);
        Assert.DoesNotContain("7c1e", output + error);
        Assert.DoesNotContain("93ab", output + error);
    }

    [TestMethod]
    [DataRow("password", First + "\n" + Second + "\n", true, "Nothing was changed. These were two different passwords.\nDo it again.")]
    [DataRow("password", First + "\n", true, "Nothing was changed. These were two different passwords.\nDo it again.", DisplayName = "The end of the input")]
    [DataRow("password", "7c1e\n7c1e\n", true, "Nothing was changed.\npassword: This password must have at least 8 characters.\nDo it again with another password.")]
    [DataRow("password", "", true, "Nothing was changed.\npassword: A password cannot be empty. Set it to null when there is none.\nDo it again with another password.")]
    [DataRow("password", First + "\n" + First + "\n", false, "Only a person at a terminal can type a password.\nRun this command yourself at a terminal, without '--json' and without a pipe.")]
    [DataRow("password=" + First, "", true, "Nothing was changed.\npassword: Other programs can read this argument, so leave the text of a password out. Write only its path, and this command asks for it.\n'melody settings get melody.network' shows the settings.")]
    [DataRow("passwords", "", true, "Nothing was changed.\npasswords: This has no value. Write an equals sign and the value behind it.\n'melody settings get melody.network' shows the settings.")]
    public async Task AWrongPassword_IsNotSent(string change, string input, bool isTerminal, string expected)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Network, change], input, isTerminal);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.EndsWith(expected, error);
        Assert.DoesNotContain("7c1e", error);
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    public async Task APassword_IsNotTypedForAProgram()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Network, "password", "--json"], $"{First}\n{First}\n", isTerminal: true);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.AreEqual("Only a person at a terminal can type a password.", JsonElement.Parse(error).GetProperty("error").GetString());
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    public async Task APassword_IsAWord()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Values = ([new("password", """{"$secret":true}""", "machine"), new("networks/home/password", """{"$secret":false}""", "machine"), new("retries", "3", "default")], []);
        (_, string output, _) = await ToolHome.RunAsync(["settings", "get", Network]);
        Assert.MatchesRegex("""
            password +\(password\) +machine +A password\.
            networks/home/password +\(password that cannot be used any more\) +machine +Its password\.
            retries +3 +default +How often it tries\.$
            """.ReplaceLineEndings("\n"), output);

        // No password is a value too.
        home.Settings.Preview = static (_, _) => new([], [new("password", "A password.", "set", new("password", """{"$secret":true}""", "machine"), new("password", "null", "machine"), """{"$secret":true}""", "null")]);
        string file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{"password":null}}""");
        (_, output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--dry-run"]);
        Assert.Contains("\n    Now:  password, from: machine. This machine sets password.\n    Then: null, from: machine. This machine sets null.", output);
    }

    [TestMethod]
    public async Task Entries_AreRemoved_AndReset()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "remove", Network, Card, "cards/52:54:00:00:00:01"])).ExitCode);
        Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "reset", Network, "nameServers", "--reason=Back"])).ExitCode);
        Assert.AreSequenceEqual([new SettingEdit(Card, SettingEditKind.Remove), new SettingEdit("cards/52:54:00:00:00:01", SettingEditKind.Remove)], home.Settings.Requests[0].Edits);
        Assert.AreSequenceEqual([new SettingEdit("nameServers", SettingEditKind.Reset)], home.Settings.Requests[1].Edits);
        Assert.AreEqual("Back", home.Settings.Requests[1].Reason);
    }

    [TestMethod]
    public async Task AnEarlierVersion_ComesBack()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", "undo", Network]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("This machine has no earlier version of melody.network.", error);
        Assert.IsEmpty(home.Settings.Requests);

        home.Settings.History =
        [
            new(12, DateTimeOffset.Now, "melody.devlink", "desk", "A\u202e reason", ["nameServers", $"{Card}/address"], "laptop"),
            new(9, DateTimeOffset.Now, "test.good", null, null, ["retries"]),
            new(0, DateTimeOffset.Now, "melody.system", null, null, []),
        ];
        (exitCode, string output, _) = await ToolHome.RunAsync(["settings", "history", Network]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex($"""^VERSION +TIME +BY +CHANGED +REASON\n12 +[\d:]+ +desk, allowed by laptop +nameServers, {Card}/address +"A reason"\n9 +[\d:]+ +test\.good +retries\n0$""", output);
        (_, output, _) = await ToolHome.RunAsync(["settings", "history", Network, "--json"]);
        Assert.AreEqual(3, JsonElement.Parse(output).GetArrayLength());

        // The fake writes the version into the path.
        Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "undo", Network])).ExitCode);
        Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "undo", Network, "0"])).ExitCode);
        Assert.AreSequenceEqual(["9", "0"], home.Settings.Requests.Select(static request => request.Edits.Single().Path));
        Assert.AreEqual(1, (await ToolHome.RunAsync(["settings", "undo", Network, "last"])).ExitCode);
    }

    [TestMethod]
    public async Task TheScreen_IsOnlyKept_WhenAPersonSeesIt()
    {
        await using ToolHome home = await ToolHome.StartAsync();

        // Neither a script nor an option can answer.
        foreach ((string[] more, bool isTerminal) in ((string[], bool)[])[([], false), (["--json"], true), (["--force"], false)])
        {
            (int refused, _, string why) = await ToolHome.RunAsync(["settings", "set", Display, "retries=5", .. more], "y\ny\n", isTerminal);
            Assert.AreEqual(1, refused);
            Assert.Contains("After this change, a person has to see that the screen still works.", why);
        }
        Assert.IsEmpty(home.Settings.Requests);

        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Display, "retries=5"], "y\n", isTerminal: true);
        Assert.AreEqual(0, exitCode);
        Assert.Contains("Do you see the screen? Keep the change? [y/N]", error);
        Assert.StartsWith("The change of melody.display is saved", output);
        Assert.HasCount(1, home.Settings.Confirmed);
    }

    [TestMethod]
    public async Task AScreenThatNobodySees_ComesBack()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        using var terminal = new Terminal(() =>
        {
            _ = Task.Delay(500).ContinueWith(_ => home.Settings.Expire(), TaskScheduler.Default);
            return "n";
        });
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "set", Display, "retries=5"], terminal, isTerminal: true, CancellationToken.None);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("The settings from before come back by themselves, in 60 seconds at most.", error);
        Assert.StartsWith("The change of melody.display is undone. Nobody has confirmed", output);
        Assert.IsEmpty(home.Settings.Confirmed);
    }

    [TestMethod]
    public async Task AChangeThatEndsBeforeTheAnswer_EndsTheCommandToo()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        using var answered = new ManualResetEventSlim();
        using var terminal = new Terminal(() =>
        {
            home.Settings.Expire();
            answered.Wait(TimeSpan.FromSeconds(30));
            return "y";
        });
        try
        {
            (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "set", Display, "retries=5"], terminal, isTerminal: true, CancellationToken.None);
            Assert.AreEqual(1, exitCode);
            Assert.StartsWith("The change of melody.display is undone.", output);
            Assert.IsFalse(answered.IsSet);
        }
        finally
        {
            answered.Set();
        }
    }

    [TestMethod]
    public async Task WhatOnlyAPersonCanAllow_IsAsked()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        NeedPerson(home);
        string[] command = ["settings", "set", Network, "nameServers=10.0.2.4", "--reason=For the test"];
        (int exitCode, _, string error) = await ToolHome.RunAsync(command);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("Only a person can allow this.\nNothing was changed. At a terminal, the commands melody settings set", error);
        (exitCode, _, error) = await ToolHome.RunAsync(command, "n\n", isTerminal: true);
        Assert.AreEqual(1, exitCode);
        Assert.EndsWith("Nothing was changed, and nobody is asked.", error);
        Assert.IsNull(home.Settings.Question);

        Task<(int, string, string)> asking = ToolHome.RunAsync(command, "y\n", isTerminal: true);
        await WaitForQuestionAsync(home);
        Assert.AreEqual(("For the test", "nameServers"), (home.Settings.Question!.Reason, home.Settings.Question.Changes.Single().Path));

        // The other PC can use the machine for its answer.
        while (!(await home.Machine.Device.Open<IDevlink>().ClaimAsync("another PC", 1)).IsGranted) await Task.Delay(20);
        await home.Machine.Device.Open<IDevlink>().ReleaseAsync("another PC");
        SettingsOutcome allowed = await home.Machine.Device.AllowSettingsAsync(home.Settings.Question);
        Assert.AreEqual(SettingsResult.Saved, allowed.Change?.Result);
        (exitCode, string output, error) = await asking;
        Assert.AreEqual(0, exitCode);
        Assert.Contains("The question has the number 7", error);
        Assert.Contains("melody settings allow 7", error);
        Assert.StartsWith("The change of melody.network is saved, as version 13.", output);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task AQuestionThatIsNotAllowed_ChangesNothing(bool isRefused)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        NeedPerson(home);
        home.Settings.History = [new(12, DateTimeOffset.Now, "melody.devlink", "desk", null, []), new(11, DateTimeOffset.Now, "melody.devlink", "desk", null, [])];
        using var stop = new CancellationTokenSource();
        Task<(int ExitCode, string Output, string)> asking = ToolHome.RunAsync(["settings", "undo", Network], "y\n", isTerminal: true, stop.Token);
        await WaitForQuestionAsync(home);
        Assert.AreEqual("11", home.Settings.Question!.Changes.Single().Path);
        if (isRefused)
        {
            await home.Settings.RefuseAsync(7, home.Settings.View, default);
            Assert.AreEqual((1, "A person has refused the change of melody.network. Nothing was changed."), ((await asking).ExitCode, (await asking).Output));
        }
        else
        {
            // Ctrl+C ends only the wait.
            await stop.CancelAsync();
            Assert.AreEqual((1, ""), ((await asking).ExitCode, (await asking).Output));
            Assert.IsNotNull(home.Settings.Question);
        }
    }

    [TestMethod]
    public async Task APerson_SeesTheQuestion_BeforeTheAnswer()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        Assert.AreEqual("Nobody asks for a change.", (await ToolHome.RunAsync(["settings", "proposals"])).Output);
        home.Settings.Question = new SettingsQuestion(new SettingsProposal(7, "melody.devlink", "desk", Network, "WeakensSecurity"), "1-1", "Please\nsay yes\u001b[1A",
        [
            new("nameServers", "The name servers.\nAllow this.", "reset", new("nameServers", """["10.0.2.4"]""", "machine"), new("nameServers", """["10.0.2.3"]""", "image"), """["10.0.2.4"]""", null),
            new(Card, "", "remove", new(Card, """{"address":"10.0.2.15/24"}""", "image"), null, null, "null"),
        ]);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "proposals"]);
        Assert.AreEqual(0, exitCode);
        Assert.MatchesRegex(@"^NUMBER +WHO +GROUP +RISK\n7 +The PC 'desk' +melody\.network +WeakensSecurity\n'melody settings allow <number>'", output);

        // No script and no option can allow it.
        foreach ((string[] more, bool isTerminal) in ((string[], bool)[])[([], false), (["--force"], false)])
        {
            (exitCode, _, string refused) = await ToolHome.RunAsync(["settings", "allow", "7", .. more], "y\ny\n", isTerminal);
            Assert.AreEqual(1, exitCode);
            Assert.StartsWith("Only a person can allow a change.", refused);
        }
        (exitCode, _, string error) = await ToolHome.RunAsync(["settings", "allow", "7"], "\n", isTerminal: true);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual($$"""
            The PC 'desk' asks to change melody.network.
            The risk: it can make the machine less safe.
            The requester's reason (not verified): "Please say yes"

            nameServers (reset)
              The service says about it: "The name servers. Allow this."
              Now:  ["10.0.2.4"], from: machine. This machine sets ["10.0.2.4"].
              Then: ["10.0.2.3"], from: image. This machine sets nothing.

            {{Card}} (remove)
              Now:  {"address":"10.0.2.15/24"}, from: image. This machine sets nothing.
              Then: nothing. This machine removes it.

            Do you allow this change? [y/N]
            Nothing was changed. The question stays open: 'melody settings refuse 7' ends it.
            """.ReplaceLineEndings("\n"), error);
        Assert.IsEmpty(home.Settings.Requests);

        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "allow", "7"], "y\n", isTerminal: true);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("The change of melody.network is saved, as version 13.", output);
        Assert.HasCount(1, home.Settings.Requests);
    }

    [TestMethod]
    public async Task AQuestion_IsRefused()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Question = new SettingsQuestion(new SettingsProposal(7, "test.good", null, Network, "None"), "1-1", null, []);
        (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", "refuse", "7"]);
        Assert.AreEqual((0, "The question 7 about melody.network is refused. Nothing was changed."), (exitCode, error));
        Assert.IsNull(home.Settings.Question);
        (exitCode, _, error) = await ToolHome.RunAsync(["settings", "refuse", "7"]);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("The question 7 is not open any more.\n'melody settings proposals' shows the open questions.", error);
    }

    [TestMethod]
    public async Task AChangeThatTheMachineHasForgotten_IsNotSaidToWork()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.OnWatch = static _ => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "System does not know this change.");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "set", Network, "retries=5"]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("It is not known what has become of the change of melody.network", output);
        Assert.HasCount(1, home.Settings.Requests);
    }

    [TestMethod]
    public void Question_DistinguishesPathsWithInvisibleCharacters()
    {
        SettingsQuestion question = new(new SettingsProposal(7, "sample.clock", null, Network, "None"), "v", null,
        [
            new("cards/a\u202Eb", "", "remove", null, null, null, "null"),
            new(@"cards/a\u202Eb", "", "remove", null, null, null, "null"),
        ]);
        string text = ToolText.Format(question);
        Assert.Contains("the service declares no risk", text);
        Assert.Contains("\"cards/a\\u202Eb\" (remove)", text);
        Assert.Contains("\"cards/a\\\\u202Eb\" (remove)", text);
    }

    [TestMethod]
    public void TextFromAQuestionCannotHideWhatWouldChange()
    {
        SettingsQuestion question = new(new SettingsProposal(7, "sample.clock", null, Network, "None"), "v", "Please\u001b]0;title",
        [
            new("zone", "A zone.\u001b]0;hidden", "set", null, new("zone", "\"Paris\"", "machine"), null, "\"Paris\""),
            new("place", "A place.", "set", null, new("place", "null", "machine"), null, "null"),
        ]);
        string text = ToolText.Format(question);
        Assert.DoesNotContain("\u001b", text);
        Assert.Contains("zone (set)", text);
        Assert.Contains("Then: \"Paris\", from: machine.", text);
        Assert.Contains("place (set)", text);
        Assert.Contains("This machine sets null.", text);
    }

    [TestMethod]
    public void ALongValueDoesNotPadEverySettingToItsLength()
    {
        SettingValue[] values = [new("a", $"\"{new string('x', 24000)}\"", "image"),
            .. Enumerable.Range(0, 100).Select(static n => new SettingValue($"g{n}", "1", "default"))];
        SettingsState state = new(Network, 1, "v", "{}", values, []);
        string text = ToolText.Format(new SettingsView(JsonElement.Parse("{}"), state));
        Assert.Contains(new string('x', 24000), text);
        Assert.IsLessThan(50000, text.Length);
    }

    [TestMethod]
    public void TextFromAValueCannotHideTheNextRow()
    {
        SettingValue[] values = [new("place", "\"London\\u001b]0;title\"", "machine"), new("retries", "9", "image")];
        SettingsState state = new(Network, 1, "v", "{}", values, []);
        string text = ToolText.Format(new SettingsView(JsonElement.Parse("{}"), state));
        Assert.DoesNotContain("\u001b", text);
        Assert.Contains("retries", text);
        Assert.Contains("image", text);
    }

    [TestMethod]
    public async Task RescueShowsWhatCanBeResetEvenWhenItDoesNotCount()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.More = home.Settings.More with { Overrides = """{"nameServers":["10.0.2.4"]}""", Notice = "This is the rescue mode." };
        home.Settings.Values = (s_before, []);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "get", Network]);
        Assert.AreEqual(0, exitCode);
        Assert.Contains("10.0.2.3", output);
        Assert.Contains("10.0.2.4", output);
    }

    [TestMethod]
    public async Task AskingGivesBackTheClaimBeforeThePersonDecides()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        NeedPerson(home);
        using var waiting = new ManualResetEventSlim();
        var prompted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var terminal = new Terminal(() =>
        {
            prompted.SetResult();
            waiting.Wait(TimeSpan.FromSeconds(15));
            return "n";
        });
        Task<(int ExitCode, string Output, string Error)> asking = ToolHome.RunAsync(["settings", "set", Network, "retries=5"], terminal, true, CancellationToken.None);
        try
        {
            await prompted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue((await home.Machine.Device.Open<IDevlink>().ClaimAsync("another PC", 1)).IsGranted);
        }
        finally
        {
            waiting.Set();
            await asking;
        }
    }

    [TestMethod]
    public async Task Export_WritesWhatTheMachineSets()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Overrides[Network] = """{"nameServers":["10.0.2.4"],"adapters":{"52:54:00:00:00:01":null}}""";
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "export"]);
        Assert.AreEqual((0, ""), (exitCode, error));
        Assert.AreEqual("""
            {
              "format": 1,
              "groups": {
                "melody.network": {
                  "nameServers": [
                    "10.0.2.4"
                  ],
                  "adapters": {
                    "52:54:00:00:00:01": null
                  }
                }
              }
            }
            """.ReplaceLineEndings("\n"), output);

        // A group with a name is always there. Without anything, it resets the other machine.
        string file = Path.Combine(home.Machine.Folder, "all.json");
        (exitCode, output, error) = await ToolHome.RunAsync(["settings", "export", FakeSettings.Time, Network, Network, "--output", file]);
        Assert.AreEqual((0, "", $"{file} has what this machine sets for melody.time, melody.network."), (exitCode, output, error));
        Assert.AreSequenceEqual([FakeSettings.Time, Network], JsonElement.Parse(await File.ReadAllBytesAsync(file)).GetProperty("groups").EnumerateObject().Select(static group => group.Name));

        home.Settings.More = home.Settings.More with { Notice = "The state of this system is only in the memory." };
        home.Settings.Overrides.Clear();
        (exitCode, output, error) = await ToolHome.RunAsync(["settings", "export"]);
        Assert.AreEqual((0, "The state of this system is only in the memory."), (exitCode, error));
        Assert.IsEmpty(JsonElement.Parse(output).GetProperty("groups").EnumerateObject());
        Assert.AreEqual(1, (await ToolHome.RunAsync(["settings", "export", "sample.none"])).ExitCode);
    }

    [TestMethod]
    public async Task AnExport_ReplacesOnlyTheNamedFile_AndIsPrivate()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = Path.Combine(home.Machine.Folder, "export.json"), previous = file + ".old";
        await File.WriteAllTextAsync(file, "previous");
        File.CreateHardLink(previous, file);
        Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "export", Network, "--output", file])).ExitCode);
        Assert.AreEqual("previous", await File.ReadAllTextAsync(previous));
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
    }

    /// <summary>A file without a group that cannot be read would look like a machine that sets nothing for it.</summary>
    [TestMethod]
    public async Task Export_RefusesWhatNobodyCanRead()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.More = home.Settings.More with { Problems = [new("", "The file is damaged.")], IsUncertain = true };
        string file = Path.Combine(home.Machine.Folder, "all.json");
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "export", "--output", file]);
        Assert.AreEqual((1, "", false), (exitCode, output, File.Exists(file)));
        Assert.StartsWith("It is not certain what this machine sets for melody.display. The file is damaged.\n'melody settings get melody.display' shows this group.", error);

        // A backup can supply nonempty values, but those are not the current file either.
        home.Settings.Overrides[Display] = """{"useGpu":true}""";
        Assert.AreEqual(1, (await ToolHome.RunAsync(["settings", "export", Display, "--output", file])).ExitCode);
        Assert.IsFalse(File.Exists(file));

        // The service refuses everything, but the machine still knows what it has saved. A person needs it to correct it.
        home.Settings.More = home.Settings.More with { Problems = [new("", "What this machine sets does not count: Not like this.")], IsUncertain = false };
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "export", Display]);
        Assert.AreEqual((0, "true"), (exitCode, JsonElement.Parse(output).GetProperty("groups").GetProperty(Display).GetProperty("useGpu").GetRawText()));
    }

    [TestMethod]
    public async Task Apply_ReplacesEachGroup_AndTheConnectionComesLast()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Values = (s_before, s_tried);
        string file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{"adapters":{"x":null}},"sample.none":{},"{{{Display}}}":{"retries":4},"{{{FakeSettings.Time}}}":{}}""");
        home.Settings.Answer = static request => Task.FromResult<SettingProblem[]>(request.Group == FakeSettings.Time ? [new("retries", "The service does not like this.")] : []);
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "apply", file, "--reason=From the old machine"]);
        Assert.AreEqual(1, exitCode);
        Assert.AreEqual("""
            sample.none:
              There is no group 'sample.none'.
              'melody settings' lists the groups.

            melody.display:
              After this change, a person has to see that the screen still works.
              Run this command yourself at a terminal, without '--json'. No option answers the question.

            melody.time:
              Nothing was changed.
                retries: The service does not like this.
              'melody settings get melody.time' shows the settings.

            melody.network:
              The change of melody.network is saved, as version 13. This is different now:
                nameServers is '10.0.2.4,10.0.2.5', from: machine.
                cards/52:54:00:12:34:56/address is gone.
              This PC reaches the machine at 127.0.0.1 with it.
            """.ReplaceLineEndings("\n"), output);
        Assert.StartsWith("Changing sample.none:\nChanging melody.display:\nChanging melody.time:\nChanging melody.network:\n  checking\n", error);
        Assert.AreSequenceEqual([(FakeSettings.Time, "{}"), (Network, """{"adapters":{"x":null}}""")], home.Settings.Requests.Select(static request => (request.Group, request.Edits.Single().Value!)));
        Assert.IsTrue(home.Settings.Requests.TrueForAll(static request => request is { View: "1-1", Reason: "From the old machine" }));

        // Everything is in one array, and its order is the one of the changes.
        (exitCode, output, error) = await ToolHome.RunAsync(["settings", "apply", file, "--json"]);
        Assert.AreEqual((1, ""), (exitCode, error));
        JsonElement[] results = [.. JsonElement.Parse(output).EnumerateArray()];
        Assert.AreSequenceEqual(["sample.none error", "melody.display error", "melody.time outcome", "melody.network outcome"], results.Select(static result => string.Join(' ', result.EnumerateObject().Select(static item => item.Name == "group" ? item.Value.GetString() : item.Name))));
        Assert.AreEqual("saved", results[3].GetProperty("outcome").GetProperty("change").GetProperty("step").GetString());

        // The person at the terminal sees the screen.
        home.Settings.Answer = static _ => Task.FromResult<SettingProblem[]>([]);
        file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{},"{{{Display}}}":{}}""");
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "apply", file], "y\n", isTerminal: true);
        Assert.AreEqual(0, exitCode);
        Assert.Contains("\n\nmelody.network:\n  The change of melody.network is saved", output);
    }

    [TestMethod]
    public async Task WithoutTheMachine_TheOtherGroupsAreNotTried()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = await WriteFileAsync(home, $$$"""{"{{{FakeSettings.Time}}}":{},"{{{Network}}}":{}}""");
        Assert.IsTrue((await home.Machine.Device.Open<IDevlink>().ClaimAsync("another PC", 60)).IsGranted);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("melody.time:\n  ", output);
        Assert.Contains("another PC", output);
        Assert.EndsWith("\n\nmelody.network:\n  This group was not tried because the command stopped at melody.time.\n  Try again when the machine is available.", output);
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    [DataRow("LosesConnection")]
    [DataRow("FutureRisk")]
    public async Task ADryRun_OnlyShowsWhatWouldChange(string risk)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.NetworkRisk = risk;
        string file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{"nameServers":["10.0.2.4"]},"{{{Display}}}":{"a":1},"{{{FakeSettings.Time}}}":{}}""");
        home.Settings.Preview = static (group, overrides) => group switch
        {
            Network => new([], [new("nameServers", "The name servers.", "set", new("nameServers", """["10.0.2.3"]""", "image"), new("nameServers", """["10.0.2.4"]""", "machine"), null, JsonElement.Parse(overrides).GetProperty("nameServers").GetRawText())]),
            Display => new([new("a", "There is no such setting.")], []),
            _ => new([], []),
        };
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "apply", file, "--dry-run"]);
        Assert.AreEqual((1, ""), (exitCode, error));
        Assert.AreEqual("""
            melody.display:
              This would not work:
                a: There is no such setting.

            melody.time:
              Nothing would change.

            melody.network:
              This would change:
              nameServers (set)
                The service says about it: "The name servers."
                Now:  ["10.0.2.3"], from: image. This machine sets nothing.
                Then: ["10.0.2.4"], from: machine. This machine sets ["10.0.2.4"].
            """.ReplaceLineEndings("\n"), output);
        file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{"nameServers":["10.0.2.4"]}}""");
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--dry-run", "--json"]);
        Assert.AreEqual((0, "set"), (exitCode, JsonElement.Parse(output)[0].GetProperty("preview").GetProperty("changes")[0].GetProperty("action").GetString()));
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    public async Task AWrongFile_ChangesNothing()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = Path.Combine(home.Machine.Folder, "wrong.json");
        (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual(1, exitCode);
        Assert.EndsWith("Check the file and its access.", error);

        await File.WriteAllTextAsync(file, """{"format":1,"groups":{"melody.time":{},"melody.time":{}}}""");
        (exitCode, _, error) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual((1, $"{file} cannot be applied, so nothing was changed. The file has a name twice in the same object.\n'melody settings export' writes such a file."), (exitCode, error));

        file = await WriteFileAsync(home, "{}");
        (exitCode, string output, error) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual((0, "", $"{file} has no groups, so nothing was changed."), (exitCode, output, error));
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    public async Task AnInvalidGroupName_RefusesTheFileBeforeTheFirstChange()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = await WriteFileAsync(home, """{"melody.time":{},"":{},"melody.network":{}}""");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--json"]);
        Assert.AreEqual((1, ""), (exitCode, output));
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    public async Task AnOversizedFile_IsRefused()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = await WriteFileAsync(home, "{}");
        using (var stream = File.OpenWrite(file)) stream.SetLength(32 * 1024 * 1024);
        (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("too large", error);
        Assert.IsEmpty(home.Settings.Requests);
    }

    /// <summary>Another program can make the settings, as in <c>jq … | melody settings apply /dev/stdin</c>.</summary>
    [TestMethod]
    public async Task APipe_IsReadLikeAFile()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("Only Unix has pipes with the path of a file.");
        await using ToolHome home = await ToolHome.StartAsync();
        string file = await WriteFileAsync(home, """{"melody.time":{}}"""), pipe = Path.Combine(home.Machine.Folder, "pipe");
        using (Process create = Process.Start("mkfifo", [pipe])) await create.WaitForExitAsync();
        using Process write = Process.Start("/bin/sh", ["-c", "cat \"$0\" > \"$1\"", file, pipe]);
        try
        {
            Assert.AreEqual(0, (await ToolHome.RunAsync(["settings", "apply", pipe])).ExitCode);
        }
        finally
        {
            write.Kill(); // Without a reader, it waits for one.
        }
        Assert.AreEqual(FakeSettings.Time, home.Settings.Requests.Single().Group);
    }

    [TestMethod]
    [DataRow("old")]
    [DataRow("large")]
    public async Task ARejectedGroup_DoesNotPreventTheNextOne(string why)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string text = why == "old" ? "a" : new string('a', 70_000);
        string file = await WriteFileAsync(home, $$$"""{"melody.time":{"zone":"{{{text}}}"},"melody.network":{}}""");
        home.Settings.Answer = static request => request.Group == FakeSettings.Time
            ? throw new JsonRpcException(SettingsErrorCodes.OldRevision, "The view is old.") : Task.FromResult<SettingProblem[]>([]);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--json"]);
        Assert.AreEqual(1, exitCode);
        JsonElement results = JsonElement.Parse(output);
        Assert.AreEqual(2, results.GetArrayLength());
        Assert.Contains(why == "old" ? "view is old" : "too large", results[0].GetProperty("error").GetProperty("error").GetString()!);
        Assert.AreEqual("saved", results[1].GetProperty("outcome").GetProperty("change").GetProperty("step").GetString());
        if (why == "large") Assert.AreEqual(Network, home.Settings.Requests.Single().Group);
    }

    [TestMethod]
    public async Task AnUnreachableDevice_ReportsEveryGroupAsNotTried()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        string file = await WriteFileAsync(home, """{"melody.time":{},"melody.network":{}}""");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--device", "missing", "--json"]);
        Assert.AreEqual(1, exitCode);
        JsonElement results = JsonElement.Parse(output);
        Assert.AreEqual(2, results.GetArrayLength());
        foreach (JsonElement result in results.EnumerateArray()) Assert.Contains("not tried", result.GetProperty("error").GetProperty("error").GetString()!);
        Assert.IsEmpty(home.Settings.Requests);
    }

    [TestMethod]
    [DataRow("cancel")]
    [DataRow("unknown")]
    public async Task AnUnfinishedChange_ReportsTheRestAsNotTried(string why)
    {
        await using ToolHome home = await ToolHome.StartAsync();
        using var stop = new CancellationTokenSource();
        home.Settings.OnWatch = _ =>
        {
            if (why == "unknown") throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "System has forgotten the request.");
            stop.Cancel();
            return Task.CompletedTask;
        };
        string file = await WriteFileAsync(home, """{"melody.time":{},"melody.display":{},"melody.network":{}}""");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--json"], cancellationToken: stop.Token);
        Assert.AreEqual(1, exitCode);
        JsonElement results = JsonElement.Parse(output);
        Assert.AreSequenceEqual([FakeSettings.Time, Display, Network], results.EnumerateArray().Select(static item => item.GetProperty("group").GetString()!));
        if (why == "cancel") Assert.Contains("not known", results[0].GetProperty("error").GetProperty("error").GetString()!);
        else Assert.IsTrue(results[0].GetProperty("outcome").GetProperty("isUnknown").GetBoolean());
        foreach (JsonElement result in results.EnumerateArray().Skip(1)) Assert.Contains("not tried", result.GetProperty("error").GetProperty("error").GetString()!);
        Assert.AreEqual(FakeSettings.Time, home.Settings.Requests.Single().Group);
    }

    /// <summary>The machine does not know the second group, and Ctrl+C comes while the command looks for the reason.</summary>
    [TestMethod]
    public async Task CtrlCDuringAnExplanation_StillReportsEachGroup()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        using var stop = new CancellationTokenSource();
        home.Services.OnListContracts = cancellationToken =>
        {
            stop.Cancel();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        };
        string file = await WriteFileAsync(home, """{"melody.time":{},"sample.none":{},"melody.network":{}}""");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file, "--json"], cancellationToken: stop.Token);
        Assert.AreEqual(1, exitCode);
        JsonElement results = JsonElement.Parse(output);
        Assert.AreSequenceEqual([FakeSettings.Time, "sample.none", Network], results.EnumerateArray().Select(static item => item.GetProperty("group").GetString()!));
        Assert.AreEqual("saved", results[0].GetProperty("outcome").GetProperty("change").GetProperty("step").GetString());
        Assert.AreEqual("There is no group 'sample.none'.", results[1].GetProperty("error").GetProperty("error").GetString());
        Assert.Contains("not tried", results[2].GetProperty("error").GetProperty("error").GetString()!);
    }

    [TestMethod]
    public async Task AGroupOfAFileThatNeedsAPerson_IsAsked()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        NeedPerson(home);
        string file = await WriteFileAsync(home, $$$"""{"{{{Network}}}":{"retries":4}}""");
        (int exitCode, string output, _) = await ToolHome.RunAsync(["settings", "apply", file]);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("melody.network:\n  Only a person can allow this.\n  Nothing was changed. At a terminal, the commands melody settings set, melody settings apply", output);
        (exitCode, output, _) = await ToolHome.RunAsync(["settings", "apply", file], "n\n", isTerminal: true);
        Assert.AreEqual((1, "melody.network:\n  Nothing was changed, and nobody is asked."), (exitCode, output));

        Task<(int ExitCode, string Output, string)> asking = ToolHome.RunAsync(["settings", "apply", file], "y\n", isTerminal: true);
        await WaitForQuestionAsync(home);
        Assert.AreEqual("""{"retries":4}""", home.Settings.Question!.Changes.Single().OverrideAfter);
        await home.Settings.RefuseAsync(7, home.Settings.View, default);
        Assert.AreEqual((1, "melody.network:\n  A person has refused the change of melody.network. Nothing was changed."), ((await asking).ExitCode, (await asking).Output));
    }

    [TestMethod]
    public async Task Edit_AppliesWhatThePersonSaves()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The editor of this test is a script for sh.");
        await using ToolHome home = await ToolHome.StartAsync();
        home.Settings.Overrides[Network] = """{"retries":4}""";
        using var editor = new Editor(home);
        string[] command = ["settings", "edit", Network, "--reason=By hand"];
        (int exitCode, _, string error) = await ToolHome.RunAsync(command);
        Assert.AreEqual(1, exitCode);
        Assert.StartsWith("Only a person at a terminal can use an editor.", error);
        Assert.IsEmpty(editor.Files);

        // Without a change, nothing happens. The folder of the file is only for this user.
        editor.Write("""
            mode() { if [ "$(uname)" = Darwin ]; then stat -f %Lp "$1"; else stat -c %a "$1"; fi; }
            [ "$(mode "$(dirname "$2")")" = 700 ] && [ "$(mode "$2")" = 600 ] || exit 4
            """);
        (exitCode, _, error) = await ToolHome.RunAsync(command, "", isTerminal: true);
        Assert.AreEqual((0, "Nothing was changed."), (exitCode, error));
        Assert.EndsWith("melody.network.json", editor.Files.Single());
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(editor.Files[0])));

        // A mistake can be corrected. The view is still the one of the text that the person has seen first.
        editor.Write("""if grep -q '"retries": 4' "$2"; then echo '{' > "$2"; else echo '{"format":1,"groups":{"melody.network":{"retries":5}}}' > "$2"; fi""");
        (exitCode, string output, error) = await ToolHome.RunAsync(command, "y\n", isTerminal: true);
        Assert.AreEqual(0, exitCode);
        Assert.StartsWith("Nothing was changed. The file is not valid JSON. The first mistake is in line 2.\nOpen the editor again? [y/N]\n", error);
        Assert.StartsWith("The change of melody.network is saved, as version 13.", output);
        SettingsRequest request = home.Settings.Requests.Single();
        Assert.AreEqual((Network, "1-1", "By hand", """{"retries":5}"""), (request.Group, request.View, request.Reason, request.Edits.Single().Value));
        Assert.HasCount(3, editor.Files);
        Assert.IsFalse(File.Exists(editor.Files[^1]));
    }

    [TestMethod]
    public async Task AnEditorThatFailsWithoutAChange_LeavesNothingBehind()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The editor of this test is a script for sh.");
        await using ToolHome home = await ToolHome.StartAsync();
        using var editor = new Editor(home);
        editor.Write("exit 3");
        (int exitCode, _, string error) = await ToolHome.RunAsync(["settings", "edit", Network], "", isTerminal: true);
        Assert.AreEqual(1, exitCode);
        Assert.DoesNotContain("Your text", error);
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(editor.Files.Single())));
    }

    /// <summary>What a person has written is not lost, whatever happens to the change.</summary>
    [TestMethod]
    [DataRow("problem")]
    [DataRow("old view")]
    [DataRow("other group")]
    [DataRow("editor")]
    [DataRow("cancel")]
    [DataRow("backup")]
    public async Task Edit_KeepsTheTextOfAChangeThatFails(string reason)
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The editor of this test is a script for sh.");
        await using ToolHome home = await ToolHome.StartAsync();
        using var editor = new Editor(home);
        string group = reason == "other group" ? Display : Network, text = $$$$"""{"format":1,"groups":{"{{{{group}}}}":{"retries":5}}}""";
        string end = reason switch { "editor" => "; exit 3", "backup" => "; mv \"$2\" \"$2.bak\"; exit 3", _ => "" };
        editor.Write($"echo '{text}' > \"$2\"{end}");
        home.Settings.Answer = _ => reason == "old view" ? throw new JsonRpcException(SettingsErrorCodes.OldRevision, "Something has changed.") : Task.FromResult<SettingProblem[]>([new("retries", "The service does not like this.")]);
        using var stop = new CancellationTokenSource();
        if (reason == "cancel") home.Settings.OnChange = stop.Cancel;
        (int exitCode, string output, string error) = await ToolHome.RunAsync(["settings", "edit", Network], "n\n", isTerminal: true, stop.Token);
        string file = editor.Files.Single();
        try
        {
            Assert.AreEqual((1, ""), (exitCode, output));
            Assert.Contains(reason switch
            {
                "problem" => "Nothing was changed.\n  retries: The service does not like this.\n'melody settings get melody.network' shows the settings.\nOpen the editor again? [y/N]",
                "old view" => "Something has changed.\nNothing was changed. Look at what counts now",
                "other group" => "Nothing was changed. The file needs exactly the group melody.network.",
                "cancel" => "Your text is still in",
                _ => "has ended with the code 3, so nothing was changed.",
            }, error);
            if (reason == "backup")
            {
                Assert.Contains($"Check {Path.GetDirectoryName(file)} for a backup.", error);
                file += ".bak";
            }
            else Assert.Contains($"Your text is still in {file}. Delete it when you do not need it any more.", error);
            Assert.AreEqual(text, (await File.ReadAllTextAsync(file)).Trim());
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file)!, recursive: true);
        }
    }

    /// <summary>Writes a file with these groups, as <c>melody settings export</c> does.</summary>
    private static async Task<string> WriteFileAsync(ToolHome home, string groups)
    {
        string file = Path.Combine(home.Machine.Folder, "groups.json");
        await File.WriteAllTextAsync(file, $$"""{ "format": 1, "groups": {{groups}} }""");
        return file;
    }

    /// <summary>The editor of a person: a script that gets an option of the variable and the file, and writes down the name of the file.</summary>
    private sealed class Editor : IDisposable
    {
        private readonly string? _visual = Environment.GetEnvironmentVariable("VISUAL");
        private readonly string _script, _log;

        internal Editor(ToolHome home)
        {
            string folder = Directory.CreateDirectory(Path.Combine(home.Machine.Folder, "an editor")).FullName;
            (_script, _log) = (Path.Combine(folder, "edit.sh"), Path.Combine(folder, "files"));
            Environment.SetEnvironmentVariable("VISUAL", $"/bin/sh '{_script}' --wait");
        }

        internal string[] Files => File.Exists(_log) ? File.ReadAllLines(_log) : [];

        internal void Write(string command) => File.WriteAllText(_script, $"[ \"$1\" = --wait ] || exit 9\necho \"$2\" >> '{_log}'\n{command}\n");

        public void Dispose() => Environment.SetEnvironmentVariable("VISUAL", _visual);
    }

    /// <summary>Lets the machine refuse each direct change, as one that makes it less safe.</summary>
    private static void NeedPerson(ToolHome home) => home.Settings.OnChange = static () => throw new JsonRpcException(SettingsErrorCodes.NeedsPerson, "Only a person can allow this.");

    private static async Task WaitForQuestionAsync(ToolHome home)
    {
        while (home.Settings.Question is null || home.Settings.Watching.Count < 2) await Task.Delay(20);
    }

    /// <summary>A person at a terminal.</summary>
    private sealed class Terminal(Func<string?> answer) : TextReader
    {
        public override string? ReadLine() => answer();
    }
}
