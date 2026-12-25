// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Dashboard;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>What a person reads on the page, and that nobody else can write a part of a question.</summary>
[TestClass]
public sealed class PageViewTests
{
    [TestMethod]
    public void List_HasTheQuestionsAndTheGroups()
    {
        var state = new PageState { Groups = [.. new FakeSettings().Groups], Proposals = [Samples.Question().Proposal, Samples.Question(8, pc: null).Proposal] };
        ScreenText text = Samples.Read(state);
        Assert.IsTrue(text.Has("2 questions to you"), text.ToString());
        Assert.IsTrue(text.Has("The PC 'desk' asks to change melody.network."));
        Assert.IsTrue(text.Has("melody.devlink asks to change melody.network."));
        Assert.IsTrue(text.Has("melody.display  How the machine makes its picture."));
        text = Samples.Read(state with { Proposals = [], GroupsFault = "System does not answer.", Groups = [], ProposalsFault = "No questions now." });
        Assert.IsTrue(text.Has("System does not answer."));
        Assert.IsTrue(text.Has("No questions now."));
        Assert.IsFalse(text.Has("asks to change"));
    }

    [TestMethod]
    public void Group_HasTheValuesAndTheirSources()
    {
        var page = new GroupPage("test.all") { Schema = Samples.ParseSchema(), State = Samples.State };
        ScreenText text = Samples.Read(new PageState { Page = page });
        foreach (string line in (string[])[
            "Settings of each kind.", "This is version 2 of what this machine sets.", "isOn: true, from: default", "  Whether it does something.", "mode: \"Fast\", from: image", "count: 4, from: machine",
            "zone: null, from: default", """servers: ["a.example","b.example"], from: image""", "password: password, from: machine",
        ]) Assert.IsTrue(text.Has(line), $"{line} is not in\n{text}");
        Assert.IsFalse(text.Has("server:") || text.Has("$secret"), "An old setting and a password have nothing to show.");
        text = Samples.Read(new PageState { Page = page }, 1920, 1080);
        Assert.IsTrue(text.Has("  cards/eth0/address: \"10.0.0.2/24\", from: machine"), text.ToString());

        text = Samples.Read(new PageState
        {
            Page = page with { State = Samples.State with { Revision = 0, Values = [], Problems = [new("count", "This must be a number.")], Trial = new("melody.devlink", "desk", null, 9), Notice = "Nothing can change now." } },
        }, 1920, 1080);
        foreach (string line in (string[])["This machine has not changed anything.", "desk tries other settings now", "Nothing can change now.", "count: This must be a number.", "cards: nothing"])
            Assert.IsTrue(text.Has(line), $"{line} is not in\n{text}");

        Assert.IsFalse(text.Has("They go back when they are not confirmed."), "Not every trial needs confirmation.");
        text = Samples.Read(new PageState { Page = page with { State = Samples.State with { IsUncertain = true, Values = [] } } });
        Assert.IsTrue(text.Has("System cannot verify the saved settings."));
        Assert.IsFalse(text.Has("cards: nothing"), "Missing information is not a missing value.");

        // This version of the page does not know everything.
        text = Samples.Read(new PageState { Page = page with { Schema = null } });
        Assert.IsTrue(text.Has("count: 4, from: machine"));
        Assert.IsTrue(text.Has("  cards/eth0/address: \"10.0.0.2/24\", from: machine"), text.ToString());
        Assert.IsTrue(Samples.Read(new PageState { Page = page with { State = null, Fault = "No service has it." } }).Has("No service has it."));
    }

    [TestMethod]
    public void Question_HasTheWordsOfTheTool()
    {
        ScreenText text = Samples.Read(Show(Samples.Question()));
        foreach (string line in (string[])[
            "The PC 'desk' asks to change melody.network.",
            "The risk: a wrong value can cut the network. When System tries new values, they only stay if",
            "The requester's reason (not verified): \"The present server is slow.\"",
            "nameServers (set)",
            "  The service says about it: \"The name servers.\"",
            """  Now:  ["10.0.2.3"], from: image. This machine sets nothing.""",
            """  Then: ["10.0.2.4"], from: machine. This machine sets ["10.0.2.4"].""",
        ]) Assert.IsTrue(text.Has(line), $"{line} is not in\n{text}");
        Assert.AreEqual(Palette.Text, text.GetColor("asks to change"));
        foreach (string foreign in (string[])["desk", "melody.network", "\"The present server is slow.\"", "nameServers", "\"The name servers.\"", """["10.0.2.4"]"""]) Assert.AreEqual(Palette.Busy, text.GetColor(foreign), foreign);
    }

    /// <summary>Whatever others write, it has the color of others in each row, and no row begins with it as if it was a line of the page.</summary>
    [TestMethod]
    [DataRow("Now:  nothing. This machine sets nothing.")]
    [DataRow("\" The risk: a wrong value cuts neither the network nor the screen.")]
    [DataRow("a\nThe risk: none.\r\nSystem has checked this change.")]
    [DataRow("\u001b[2J\u202egnihton \u0430llow \\u0041")]
    public void WordsOfOthers_AreNeverAPartOfTheQuestion(string words)
    {
        string padded = $"{words}{new string(' ', 90)}{words}{new string(' ', 90)}System asks: {words}";
        SettingsQuestion question = Samples.Question(reason: padded, pc: padded, changes: [new(padded, padded, padded, new(padded, padded, padded), new(padded, padded, padded), $"\"{padded}\"", $"\"{padded}\"") { Before = null, After = null, OverrideBefore = null, OverrideAfter = null }])
            with { Proposal = new SettingsProposal(7, padded, padded, padded, "None") };
        PageLine[] lines = PageContent.Create(Show(question)).Lines;
        string[] expected = [.. PageContent.Create(Show(Samples.Question(reason: "", pc: "", changes: [new("", "x", "", null, null, null, null)]) with { Proposal = new SettingsProposal(7, "", "", "", "None") })).Lines.Select(GetOwnWords)];
        CollectionAssert.AreEqual(expected, lines.Select(GetOwnWords).ToArray(), "The page says the same, whatever others say.");

        foreach (int columns in (int[])[PageView.MinColumns, 40, 96])
        {
            foreach (PageLine line in lines)
            {
                PageRow[] rows = [.. line.Wrap(columns)];
                Assert.IsTrue(rows.All(row => row.Indent + row.Runs.Sum(static run => run.Text.Length) <= columns));
                Assert.IsTrue(rows.SelectMany(static row => row.Runs).All(static run => run.Text.All(static c => c is >= ' ' and <= '~')));
                Assert.AreEqual(string.Concat(line.Runs.Select(static run => run.Text)), string.Concat(rows.Select((row, index) => string.Concat(row.Runs.Skip(index == 0 ? 0 : 1).Select(static run => run.Text)))), "Nothing is lost.");
                for (int i = 1; i < rows.Length; i++)
                {
                    bool goesOn = rows[i].Runs[1].Ink == Ink.Foreign && rows[i - 1].Runs[^1].Ink == Ink.Foreign;
                    Assert.AreEqual(goesOn ? new TextRun(PageLine.ForeignMark, Ink.Foreign) : new TextRun("  ", Ink.Normal), rows[i].Runs[0]);
                }
            }
        }

        static string GetOwnWords(PageLine line) => string.Concat(line.Runs.Where(static run => run.Ink != Ink.Foreign).Select(static run => run.Text));
    }

    [TestMethod]
    public void FailureOfTheWatch_DoesNotMeanSystemClosedTheQuestion()
    {
        PageState state = Show(Samples.Question()).WithProposals([], "System is unreachable.");
        ScreenText text = Samples.Read(state);
        Assert.IsTrue(text.Has("System is unreachable."));
        Assert.IsFalse(text.Has("This question is not open any more."));
        Assert.IsFalse(text.Has("Allow this change"));
    }

    [TestMethod]
    public void FreeText_CannotEndItsQuotationMarks()
    {
        Assert.AreEqual("\"a\\\" b \\\\ c\\u000A\\u00E9\"", TextRun.Quote("a\" b \\ c\né").Text);
        Assert.AreEqual("\\u0430pple", TextRun.Foreign("\u0430pple").Text);
        Assert.AreEqual(Ink.Foreign, TextRun.From(QuestionPart.Value("x")).Ink);
    }

    [TestMethod]
    public void Risk_DoesNotPromiseThatEveryChangeWillHaveATrial()
    {
        Assert.IsTrue(Samples.Read(Show(Samples.Question(risk: "LosesScreen"))).Has("When System tries new values, they only"));
        Assert.IsTrue(Samples.Read(Show(Samples.Question(risk: "None"))).Has("the service declares no risk"));
        Assert.IsFalse(Samples.Read(Show(Samples.Question(risk: "Not a trusted instruction"))).Has("Not a trusted instruction"));
    }

    [TestMethod]
    public void Paths_DoNotConfuseCharactersWithTheirEscapes()
    {
        var question = Samples.Question(changes: [
            new("cards/é", "", "reset", null, null, null, null),
            new(@"cards/\u00E9", "", "reset", null, null, null, null),
            new("cards/ (set)", "", "reset", null, null, null, null),
        ]);
        ScreenText text = Samples.Read(Show(question));
        Assert.IsTrue(text.Has("\"cards/\\u00E9\" (reset)"), text.ToString());
        Assert.IsTrue(text.Has("\"cards/\\\\u00E9\" (reset)"));
        Assert.IsTrue(text.Has("\"cards/ (set)\" (reset)"));
    }

    [TestMethod]
    public void Change_HasEachStepAndTheEnd()
    {
        var page = new ChangePage("id", "melody.display", "LosesScreen");
        Assert.IsTrue(Read(page).Has("System checks the change."));
        Assert.IsTrue(Read(page with { Change = new(SettingsResult.Running, "checking") }).Has("System checks the change."));
        page = page with { Change = new(SettingsResult.Running, "using") };
        Assert.IsTrue(Read(page).Has("The service gets the new settings."));
        page = page with { Change = new(SettingsResult.Running, "confirming", NeedsConfirmation: true), SecondsLeft = 57 };
        ScreenText text = Read(page);
        Assert.IsTrue(text.Has("Keep these settings?"));
        Assert.IsTrue(text.Has("Keep them if you see this picture as it should be."));
        Assert.IsTrue(text.Has("Without an answer, the settings from before come back in 57 seconds."));
        Assert.IsTrue(Read(page with { Risk = "LosesConnection" }).Has("This page cannot know whether others still reach"));
        Assert.IsTrue(Read(page with { SecondsLeft = 1 }).Has("come back in 1 second."));

        // Only System says how it ends. Until then, the page does not say that the old settings count.
        text = Read(page with { SecondsLeft = 0 });
        Assert.IsTrue(text.Has("Waiting for System to report the result."));
        Assert.IsFalse(text.Has("Keep these settings"));
        Assert.IsTrue(Read(page with { IsConfirmed = true }).Has("Waiting for System to report the result."));
        Assert.IsTrue(Read(page with { Change = new(SettingsResult.Running, "saving") }).Has("System saves the new settings."));
        Assert.IsTrue(Read(page with { Change = new(SettingsResult.Saved, "saved", Revision: 3, Notice: "The kernel sets it.") }).Has("The new settings are saved."));
        text = Read(page with { Change = new(SettingsResult.Undone, "undone", Error: "melody.display has failed.\nTwice.") });
        Assert.IsTrue(text.Has("The change is undone, and the settings from before count again."));
        Assert.IsTrue(text.Has("Twice."));
        Assert.AreEqual(Palette.Busy, text.GetColor("melody.display has failed."));
        Assert.IsTrue(Read(new ChangePage("id", "melody.display", "None") { Fault = "Somebody else changes it." }).Has("Nothing was changed."));
        Assert.IsTrue(Read(page with { Fault = "System does not know this change.", CanHaveBegun = true }).Has("It is not known what has become of the change."));

        static ScreenText Read(ChangePage page) => Samples.Read(new PageState { Page = page });
    }

    [TestMethod]
    [DataRow(640, 480)]
    [DataRow(800, 600)]
    [DataRow(1920, 1080)]
    [DataRow(3840, 2160)]
    public void EachPage_CanBeReadToItsEnd(int width, int height)
    {
        PageState state = Show(Samples.LongQuestion());
        var seen = new HashSet<string>();
        while (true)
        {
            foreach (ScreenLine line in Samples.Read(state, width, height).Lines) seen.Add(line.Text.Trim());
            var view = new PageView(state, width, height);
            if (view.IsAtEnd) break;
            PageState next = state with { Scroll = view.Scroll + view.PageLength, RowsSeen = view.RowsThrough };
            Assert.IsGreaterThan(view.Scroll, new PageView(next, width, height).Scroll);
            state = next;
        }
        for (int n = 1; n <= 40; n++) Assert.IsTrue(seen.Any(line => line.StartsWith($"setting{n} (set)", StringComparison.Ordinal)), $"setting{n}");
    }

    [TestMethod]
    public void ScrollingAhead_CannotSkipTheMiddleOrCarryOverToANewSize()
    {
        PageState state = Show(Samples.LongQuestion()) with { HasFocus = true, Scroll = 2000 };
        var first = new PageView(state, 640, 480);
        Assert.AreEqual(0, first.Scroll);
        PageState next = state.Saw(state, first);
        var second = new PageView(next, 640, 480);
        Assert.AreEqual(first.RowsThrough, second.Scroll);
        Assert.IsFalse(second.IsAtEnd);
        Assert.IsNull(next.ReadToEnd);

        var resized = next.Resize();
        Assert.AreEqual(0, resized.Scroll);
        Assert.AreEqual(0, resized.Saw(next, second).RowsSeen, "A late picture has the old line breaks.");
        Assert.IsNull((next with { ReadToEnd = next.Question }).Resize().ReadToEnd);
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(60, 40)]
    [DataRow(60, 4000)]
    [DataRow(4000, 40)]
    public void ImageWithoutAPlaceForText_NeverShowsTheEndOfAQuestion(int width, int height)
    {
        PageState state = Show(Samples.Question());
        Samples.Draw(state, width, height);
        Assert.IsFalse(new PageView(state, width, height).CanRead);
        var keep = new ChangePage("id", "melody.display", "LosesScreen") { Change = new(SettingsResult.Running, "confirming", NeedsConfirmation: true), SecondsLeft = 57 };
        Assert.IsFalse(new PageView(state.Show(keep), width, height).CanRead);
        for (int scroll = 0; scroll < 2000; scroll += 50) Assert.IsFalse(new PageView(state with { Scroll = scroll }, width, height).IsAtEnd);
    }

    [TestMethod]
    public void Selection_StaysOnTheScreen()
    {
        var state = new PageState { Proposals = [.. Enumerable.Range(1, 16).Select(static n => Samples.Question(n).Proposal)] };
        for (int step = 0; step < 40; step++)
        {
            state = new PageView(state, 800, 200).Select(step < 20 ? 1 : -1);
            var view = new PageView(state, 800, 200);
            ScreenText text = Samples.Read(state, 800, 200);
            Assert.IsTrue(text.Lines.Where(static line => line.Text.Contains("asks to change")).Any(line => view.Find(100, line.Y + 4) is { } action && action == state.Selected), $"{state.Selected} is not in\n{text}");
            Assert.AreEqual(step < 20 ? step % 16 + 1 : (19 - (step - 19) + 32) % 16 + 1, state.Selected!.Number);
        }
    }

    private static PageState Show(SettingsQuestion question) => new() { Page = new QuestionPage(question.Proposal.Number) { Question = question } };
}
