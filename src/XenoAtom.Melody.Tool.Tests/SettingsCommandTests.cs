// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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
            The reason in the words of who asks, which nobody has checked: "Please say yes"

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
