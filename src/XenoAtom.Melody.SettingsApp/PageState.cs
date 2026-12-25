// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>What a person can do on a page.</summary>
/// <param name="Command">What to do.</param>
/// <param name="Number">The number of the question, for <see cref="PageCommand.OpenQuestion"/>.</param>
/// <param name="Name">The name of the group, for <see cref="PageCommand.OpenGroup"/>.</param>
internal sealed record PageAction(PageCommand Command, int Number = 0, string? Name = null);

/// <summary>The things that a <see cref="PageAction"/> can do.</summary>
internal enum PageCommand
{
    /// <summary>Goes to the list.</summary>
    Back,
    OpenQuestion,
    OpenGroup,

    /// <summary>Answers the question on the screen with yes.</summary>
    Allow,

    /// <summary>Answers the question on the screen with no.</summary>
    Refuse,

    /// <summary>Says that the new settings work.</summary>
    Keep,
}

/// <summary>A page.</summary>
internal abstract record Page;

/// <summary>The first page: the open questions and all groups.</summary>
internal sealed record ListPage : Page;

/// <summary>What counts for a group now, and why.</summary>
/// <param name="Group">Its name.</param>
internal sealed record GroupPage(string Group) : Page
{
    /// <summary>Gets what the service says about its settings, or <see langword="null"/> when it is not known, also because this version of the page does not understand it.</summary>
    internal SettingsSchema? Schema { get; init; }

    internal SettingsState? State { get; init; }

    /// <summary>Gets why the values are not known, or <see langword="null"/>.</summary>
    internal string? Fault { get; init; }
}

/// <summary>A question to the person in front of the screen.</summary>
/// <param name="Number">Its number.</param>
internal sealed record QuestionPage(int Number) : Page
{
    /// <summary>Gets the question, or <see langword="null"/> before it is known. It is always the same object, and an answer is only for this one.</summary>
    internal SettingsQuestion? Question { get; init; }

    /// <summary>Gets whether nobody can answer it any more. This never changes back.</summary>
    internal bool IsClosed { get; init; }

    /// <summary>Gets whether the person has refused it, and System does not know it yet.</summary>
    internal bool IsRefused { get; init; }

    /// <summary>Gets why the question or its end is not known, or <see langword="null"/>.</summary>
    internal string? Fault { get; init; }
}

/// <summary>A change of the settings that a person has begun or allowed here, until its end.</summary>
/// <param name="Id">The id of the change. Only this page knows it.</param>
/// <param name="Group">The name of the group.</param>
/// <param name="Risk">What a wrong value can break, as in <see cref="SettingsGroup.Risk"/>.</param>
internal sealed record ChangePage(string Id, string Group, string Risk) : Page
{
    /// <summary>Gets the last state that System has told, or <see langword="null"/> while it checks the change.</summary>
    internal SettingsChange? Change { get; init; }

    /// <summary>Gets how long the present step can still take, which counts down here.</summary>
    internal int? SecondsLeft { get; init; }

    /// <summary>Gets whether the person has said that the new settings work.</summary>
    internal bool IsConfirmed { get; init; }

    /// <summary>Gets why the change has not begun, or why its end is not known, or <see langword="null"/>.</summary>
    internal string? Fault { get; init; }

    /// <summary>Gets whether the change can have begun, although there is a <see cref="Fault"/>.</summary>
    internal bool CanHaveBegun { get; init; }

    /// <summary>Gets whether System does nothing for the change any more. Only System ends it: this page never does it by itself, whatever its own clock says.</summary>
    internal bool HasEnded => Fault is not null || Change is { Result: not SettingsResult.Running };

    /// <summary>Gets whether the person has to say now whether the new settings work.</summary>
    internal bool IsAsking => !HasEnded && !IsConfirmed && Change is { NeedsConfirmation: true } && SecondsLeft > 0;
}

/// <summary>
/// Everything that the app shows. Two equal states have the same picture. It also decides when an answer counts, see <see cref="CanAnswer"/>.
/// </summary>
internal sealed record PageState
{
    /// <summary>Gets the groups, sorted by their name.</summary>
    internal SettingsGroup[] Groups { get; init; } = [];

    /// <summary>Gets why the groups are not known, or <see langword="null"/>.</summary>
    internal string? GroupsFault { get; init; }

    /// <summary>Gets the open questions, the oldest first.</summary>
    internal SettingsProposal[] Proposals { get; init; } = [];

    /// <summary>Gets why the questions are not known, or <see langword="null"/>.</summary>
    internal string? ProposalsFault { get; init; }

    internal Page Page { get; init; } = new ListPage();

    /// <summary>Gets what the keyboard has chosen. On a question it is nothing at first.</summary>
    internal PageAction? Selected { get; init; }

    /// <summary>Gets what is under the pointer.</summary>
    internal PageAction? Hovered { get; init; }

    /// <summary>Gets how many rows of the page are above the screen.</summary>
    internal int Scroll { get; init; }

    /// <summary>Gets whether the keys come to this app, which also means that the screen shows it.</summary>
    internal bool HasFocus { get; init; }

    /// <summary>Gets whether a program has typed or moved the pointer since the last thing that a person did.</summary>
    internal bool IsProgramTyping { get; init; }

    /// <summary>Gets how often something has happened after which a person has to look at the screen again before an answer counts.</summary>
    internal int Interruptions { get; init; }

    /// <summary>Gets for which <see cref="Question"/> an answer counts, or <see langword="null"/>.</summary>
    internal object? ReadyFor { get; init; }

    /// <summary>Gets the <see cref="Question"/> whose end was on the screen, or <see langword="null"/>.</summary>
    internal object? ReadToEnd { get; init; }

    /// <summary>
    /// Gets what the person is asked now: a question of somebody else, or whether to keep the settings of a change. It is an object that no other question has, so an answer can never go to another one. It is
    /// <see langword="null"/> when there is nothing to answer.
    /// </summary>
    internal object? Question => Page switch
    {
        QuestionPage { IsClosed: false, IsRefused: false, Question: { } question } => question,
        ChangePage { IsAsking: true } change => change.Id,
        _ => null,
    };

    /// <summary>
    /// Gets whether an answer counts now. The screen has shown the question for some time, with the focus and without an interruption. To allow something, its end must have been on the screen too. So neither a key that was
    /// meant for something else, nor a program that moves the pointer or the window at the right moment, gives an answer.
    /// </summary>
    internal bool CanAnswer(PageCommand command) => ReadyFor is { } ready && ReferenceEquals(ready, Question) && HasFocus && command switch
    {
        PageCommand.Allow => Page is QuestionPage && ReferenceEquals(ReadToEnd, ready),
        PageCommand.Refuse => Page is QuestionPage,
        PageCommand.Keep => Page is ChangePage,
        _ => false,
    };

    /// <summary>Goes to another page.</summary>
    internal PageState Show(Page page) => this with { Page = page, Selected = null, Hovered = null, Scroll = 0 };

    /// <summary>From now on, the person has to look at the question again before an answer counts.</summary>
    internal PageState Interrupt() => this with { Interruptions = Interruptions + 1, ReadyFor = null };

    /// <summary>The question has been on the screen for long enough, if nothing has happened since <paramref name="shown"/>.</summary>
    internal PageState GetReady(PageState shown) =>
        shown.Question is { } question && ReferenceEquals(question, Question) && shown.Interruptions == Interruptions && HasFocus ? this with { ReadyFor = question } : this;

    /// <summary>Takes the open questions. The one on the screen can be gone.</summary>
    internal PageState WithProposals(SettingsProposal[] proposals, string? fault = null)
    {
        PageState next = this with { Proposals = proposals, ProposalsFault = fault };
        if (Page is not QuestionPage { IsClosed: false } page || Array.Exists(proposals, proposal => proposal.Number == page.Number)) return next;
        return fault is null && page.IsRefused ? next.Show(new ListPage()) : next with { Page = page with { IsClosed = true } };
    }

    /// <summary>Takes what becomes of a change, if the page still shows this one and it has not ended. A late message changes nothing.</summary>
    internal PageState WithChange(string id, Func<ChangePage, ChangePage> change) => Page is ChangePage { HasEnded: false } page && page.Id == id ? this with { Page = change(page) } : this;
}
