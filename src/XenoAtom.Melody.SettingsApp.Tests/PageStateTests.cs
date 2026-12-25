// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>When an answer counts.</summary>
[TestClass]
public sealed class PageStateTests
{
    private static readonly SettingsQuestion s_question = Samples.Question();
    private static readonly PageState s_shown = new() { HasFocus = true, Proposals = [s_question.Proposal], Page = new QuestionPage(7) { Question = s_question }, ReadToEnd = s_question };
    private static readonly PageState s_ready = s_shown.GetReady(s_shown);

    [TestMethod]
    public void Answer_CountsForTheQuestionThatWasOnTheScreen()
    {
        Assert.IsFalse(s_shown.CanAnswer(PageCommand.Allow) || s_shown.CanAnswer(PageCommand.Refuse));
        Assert.IsTrue(s_ready.CanAnswer(PageCommand.Allow) && s_ready.CanAnswer(PageCommand.Refuse));
        Assert.IsFalse(s_ready.CanAnswer(PageCommand.Keep) || s_ready.CanAnswer(PageCommand.Back));

        // An equal question is another one: System has started again, or somebody has asked the same twice.
        SettingsQuestion again = Samples.Question();
        Assert.IsFalse((s_ready with { Page = new QuestionPage(7) { Question = again } }).CanAnswer(PageCommand.Refuse));
        Assert.IsFalse((s_shown with { Page = new QuestionPage(7) { Question = again } }).GetReady(s_shown).CanAnswer(PageCommand.Refuse));
    }

    [TestMethod]
    public void QuestionWithoutItsEnd_CanOnlyBeRefused()
    {
        PageState state = s_ready with { ReadToEnd = null };
        Assert.IsTrue(state.CanAnswer(PageCommand.Refuse));
        Assert.IsFalse(state.CanAnswer(PageCommand.Allow));
        Assert.IsFalse((s_ready with { ReadToEnd = Samples.Question() }).CanAnswer(PageCommand.Allow));
    }

    [TestMethod]
    public void Interruption_NeedsAnotherLook()
    {
        PageState interrupted = s_ready.Interrupt();
        Assert.IsFalse(interrupted.CanAnswer(PageCommand.Refuse));
        Assert.IsFalse(interrupted.GetReady(s_shown).CanAnswer(PageCommand.Refuse), "The time has begun before the interruption.");
        Assert.IsTrue(interrupted.GetReady(interrupted).CanAnswer(PageCommand.Refuse));
        PageState behind = interrupted with { HasFocus = false };
        Assert.IsFalse(behind.GetReady(behind).CanAnswer(PageCommand.Refuse));
        Assert.IsFalse((s_ready with { HasFocus = false }).CanAnswer(PageCommand.Refuse));
    }

    [TestMethod]
    public void QuestionThatIsGone_NeverComesBack()
    {
        PageState closed = s_ready.WithProposals([Samples.Question(8).Proposal]);
        Assert.IsNull(closed.Question);
        Assert.IsFalse(closed.CanAnswer(PageCommand.Refuse));
        PageState again = closed.WithProposals([s_question.Proposal]);
        Assert.IsNull(again.GetReady(again).Question, "Another question can have its number after a new start of System.");
        Assert.IsNull(s_ready.WithProposals([], "System does not answer.").Question);

        // The one that this person has refused goes without a word.
        PageState refused = s_ready with { Page = new QuestionPage(7) { Question = s_question, IsRefused = true } };
        Assert.IsNull(refused.Question);
        Assert.IsInstanceOfType<ListPage>(refused.WithProposals([]).Page);
        Assert.IsInstanceOfType<QuestionPage>(refused.WithProposals([], "System does not answer.").Page);
    }

    [TestMethod]
    public void Confirmation_IsAskedOnlyWhileSystemWaitsForIt()
    {
        var page = new ChangePage("a", "melody.display", "LosesScreen") { Change = new(SettingsResult.Running, "confirming", NeedsConfirmation: true), SecondsLeft = 50 };
        PageState state = new() { HasFocus = true, Page = page };
        PageState ready = state.GetReady(state);
        Assert.IsTrue(ready.CanAnswer(PageCommand.Keep));
        Assert.IsFalse(ready.CanAnswer(PageCommand.Allow) || ready.CanAnswer(PageCommand.Refuse));
        Assert.IsTrue(ready.WithChange("a", static page => page with { SecondsLeft = 49 }).CanAnswer(PageCommand.Keep), "The countdown is no interruption.");
        foreach (ChangePage other in (ChangePage[])[
            page with { SecondsLeft = 0 }, page with { IsConfirmed = true }, page with { Change = new(SettingsResult.Running, "saving") }, page with { Change = new(SettingsResult.Undone, "undone", NeedsConfirmation: true) }, page with { Fault = "Gone" },
            page with { Id = new string('a', 1) }])
        {
            Assert.IsFalse((ready with { Page = other }).CanAnswer(PageCommand.Keep), other.ToString());
        }
    }

    [TestMethod]
    public void LateMessage_ChangesNothing()
    {
        var page = new ChangePage("a", "melody.display", "LosesScreen") { Change = new(SettingsResult.Saved, "saved") };
        PageState state = new() { Page = page };
        Assert.AreSame(state, state.WithChange("a", static page => page with { Fault = "Late" }));
        PageState running = new() { Page = page with { Change = null } };
        Assert.AreSame(running, running.WithChange("b", static page => page with { Fault = "Another one" }));
        Assert.AreSame(s_ready, s_ready.WithChange("a", static page => page with { Fault = "Late" }));
    }
}
