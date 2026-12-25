// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>What a person can do on a page.</summary>
/// <param name="Command">What to do.</param>
/// <param name="Number">The number of the question, for <see cref="PageCommand.OpenQuestion"/>, or of the field, for <see cref="PageCommand.Type"/>.</param>
/// <param name="Name">The name of the group, for <see cref="PageCommand.OpenGroup"/>, of the setting, for <see cref="PageCommand.OpenEditor"/>, or the value, for <see cref="PageCommand.Choose"/>.</param>
internal sealed record PageAction(PageCommand Command, int Number = 0, string? Name = null);

/// <summary>The things that a <see cref="PageAction"/> can do.</summary>
internal enum PageCommand
{
    /// <summary>Goes to the page before.</summary>
    Back,
    OpenQuestion,
    OpenGroup,
    OpenEditor,

    /// <summary>Types into a field. The one that is chosen gets the keys.</summary>
    Type,

    /// <summary>Takes one of the possible values. Nothing is changed before <see cref="Save"/>.</summary>
    Choose,

    /// <summary>Changes the setting to the value in the editor.</summary>
    Save,

    /// <summary>Removes what this machine sets.</summary>
    Reset,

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

/// <summary>A page with the values of a group.</summary>
/// <param name="Group">The name of the group.</param>
internal abstract record ValuesPage(string Group) : Page
{
    /// <summary>Gets what the service says about its settings, or <see langword="null"/> when it is not known, also because this version of the page does not understand it.</summary>
    internal SettingsSchema? Schema { get; init; }

    internal SettingsState? State { get; init; }

    /// <summary>Gets why the values are not known, or <see langword="null"/>.</summary>
    internal string? Fault { get; init; }
}

/// <summary>What counts for a group now, and why.</summary>
/// <param name="Group">Its name.</param>
internal sealed record GroupPage(string Group) : ValuesPage(Group);

/// <summary>The editor of one setting. For a password it has no text: <see cref="PasswordInput"/> keeps what a person types, and nothing of it is on the screen.</summary>
/// <param name="Group">The name of the group.</param>
/// <param name="Name">The name of the setting.</param>
/// <param name="Shape">The kind of setting these fields were created for, even after reloading the schema.</param>
internal sealed record EditPage(string Group, string Name, SettingShape Shape) : ValuesPage(Group)
{
    /// <summary>Gets what the fields have, see <see cref="SettingEditor"/>. A list has one for each value, and an empty one at the end.</summary>
    internal string[] Texts { get; init; } = [];

    /// <summary>Gets what is wrong with the value, or <see langword="null"/>.</summary>
    internal string? Problem { get; init; }

    /// <summary>Gets the setting, or <see langword="null"/> when it is not known, or its service has none with this name any more.</summary>
    internal SettingMember? Setting => Schema?.Root.Find(Name);

    /// <summary>Gets the path of the setting in a request.</summary>
    internal string Path => SettingPath.Append(string.Empty, Name);

    /// <summary>Gets the values that a change is for, or <see langword="null"/> when there can be no change now.</summary>
    internal SettingsState? Before => State is { Trial: null } state && Setting is { } setting && SettingEditor.FindObstacle(this) is null && SettingEditor.FindObstacle(setting, Schema!, state) is null ? state : null;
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
    /// <summary>Gets the editor that the change comes from, or <see langword="null"/> when somebody else has asked for it. A person can go back to it when nothing was changed.</summary>
    internal EditPage? Editor { get; init; }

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

    /// <summary>Gets whether System has refused the change, so nothing has happened.</summary>
    internal bool HasNotBegun => Fault is not null && !CanHaveBegun;

    /// <summary>Gets whether System gave a result or the page cannot follow the change any more. The local countdown never ends it.</summary>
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

    /// <summary>Gets whether the screen has shown the present <see cref="Question"/> for long enough. It can be another one than <see cref="ReadyFor"/>, for example when the values in an editor have changed.</summary>
    internal bool IsReady => ReadyFor is { } ready && ReferenceEquals(ready, Question);

    /// <summary>Gets how many consecutive rows of the question the screen has shown, from its beginning.</summary>
    internal int RowsSeen { get; init; }

    /// <summary>Gets the <see cref="Question"/> whose end was on the screen, or <see langword="null"/>.</summary>
    internal object? ReadToEnd { get; init; }

    /// <summary>
    /// Gets what the person is asked now: a question of somebody else, whether to keep the settings of a change, or what to do with the values in an editor. It is an object that no other question has, so an answer can
    /// never go to another one. It is <see langword="null"/> when there is nothing to answer.
    /// </summary>
    internal object? Question => Page switch
    {
        QuestionPage { IsClosed: false, IsRefused: false, Fault: null, Question: { } question } => question,
        ChangePage { IsAsking: true } change => change.Id,
        EditPage page => page.Before,
        _ => null,
    };

    /// <summary>
    /// Gets whether an answer counts now. The screen has shown the question for some time, with the focus and without an interruption. To allow something, its end must have been on the screen too. So neither a key that was
    /// meant for something else, nor a program that moves the pointer or the window at the right moment, gives an answer.
    /// </summary>
    internal bool CanAnswer(PageCommand command) => IsReady && HasFocus && command switch
    {
        PageCommand.Allow => Page is QuestionPage && ReferenceEquals(ReadToEnd, ReadyFor),
        PageCommand.Refuse => Page is QuestionPage,
        PageCommand.Keep => Page is ChangePage,
        PageCommand.Save => Page is EditPage,
        PageCommand.Reset => Page is EditPage { Before: { } before, Setting: { } setting } && SettingEditor.IsSet(setting, before),
        _ => false,
    };

    /// <summary>System can require a network confirmation even when the schema declares no risk.</summary>
    internal SettingRisk GetRisk(EditPage editor) => editor.Schema!.Risk == SettingRisk.None && Array.Exists(Groups, group => group.Name == editor.Group && group.Risk == nameof(SettingRisk.LosesConnection))
        ? SettingRisk.LosesConnection : editor.Schema.Risk;

    /// <summary>Goes to another page.</summary>
    internal PageState Show(Page page) => Interrupt() with { Page = page, Selected = null, Scroll = 0, RowsSeen = 0, ReadToEnd = null };

    /// <summary>From now on, the person has to look at the question again before an answer counts.</summary>
    internal PageState Interrupt() => this with { Interruptions = Interruptions + 1, ReadyFor = null, Selected = Question is null && Page is not EditPage ? Selected : null, Hovered = null };

    /// <summary>The rows break at different words now. An answer needs the new picture.</summary>
    internal PageState Resize() => Interrupt() with { Scroll = Question is null ? Scroll : 0, RowsSeen = 0, ReadToEnd = null };

    private bool StillShows(PageState shown) => shown.HasFocus && HasFocus && shown.Question is { } question && ReferenceEquals(question, Question) && shown.Interruptions == Interruptions;

    /// <summary>Counts only the rows of this question that made it to the screen, in this size and without an interruption.</summary>
    internal PageState Saw(PageState shown, PageView view) =>
        StillShows(shown) && view.CanRead && view.Scroll <= RowsSeen && view.RowsThrough > RowsSeen
            ? this with { RowsSeen = view.RowsThrough, ReadToEnd = view.IsAtEnd ? Question : null }
            : this;

    /// <summary>The question has been on the screen for long enough, if nothing has happened since <paramref name="shown"/>.</summary>
    internal PageState GetReady(PageState shown) =>
        StillShows(shown) ? this with { ReadyFor = Question } : this;

    /// <summary>Only the page that asked for a question can take the reply. A later page can have the same number.</summary>
    internal PageState WithQuestion(QuestionPage waiting, SettingsQuestion? question, string? fault)
    {
        if (!ReferenceEquals(waiting, Page)) return this;
        PageState next = this with { Page = waiting with { Question = question, Fault = fault } };
        return next.WithProposals(Proposals, ProposalsFault);
    }

    /// <summary>Takes the open questions. The one on the screen can be gone.</summary>
    internal PageState WithProposals(SettingsProposal[] proposals, string? fault = null)
    {
        PageState next = this with { Proposals = proposals, ProposalsFault = fault };
        if (Page is not QuestionPage { IsClosed: false, IsRefused: false } page || Array.Exists(proposals, proposal => proposal.Number == page.Number && (page.Question is null || page.Question.Proposal == proposal))) return next;
        return next.Show(page with { IsClosed = true, Fault = fault });
    }

    /// <summary>Changes what a person has put into the editor. The problem of before does not count for it any more.</summary>
    /// <param name="number">The number of the field.</param>
    /// <param name="text">Its text.</param>
    internal PageState WithText(int number, string text)
    {
        if (Page is not EditPage { Setting: { } setting } page || number >= page.Texts.Length) return this;
        string[] texts = [.. page.Texts];
        texts[number] = text;
        return this with { Page = page with { Texts = SettingEditor.AddEmptyField(setting.Type, texts), Problem = null } };
    }

    /// <summary>Takes what becomes of a change, if the page still shows this one and it has not ended. A late message changes nothing.</summary>
    internal PageState WithChange(string id, Func<ChangePage, ChangePage> change)
    {
        if (Page is not ChangePage { HasEnded: false } page || page.Id != id) return this;
        ChangePage next = change(page);
        return page.IsAsking != next.IsAsking ? Show(next) : this with { Page = next };
    }
}
