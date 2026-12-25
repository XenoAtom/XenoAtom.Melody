// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.SettingsApp;

/// <summary>A button.</summary>
/// <param name="Text">Its text.</param>
/// <param name="Action">What it does.</param>
/// <param name="IsEnabled">Whether it does it now. It has the same place when it does not.</param>
internal sealed record PageButton(string Text, PageAction Action, bool IsEnabled = true);

/// <summary>What a page has to say: its title, the lines, the buttons below them, and a hint for the person.</summary>
/// <param name="Title">The title.</param>
/// <param name="Lines">The lines.</param>
/// <param name="Buttons">The buttons, from left to right.</param>
/// <param name="Hint">What to do now.</param>
internal sealed partial record PageContent(string Title, PageLine[] Lines, PageButton[] Buttons, string Hint)
{
    /// <summary>Gets everything that the keyboard can choose, in its order.</summary>
    internal IEnumerable<PageAction> Actions => [.. Lines.Select(static line => line.Action).OfType<PageAction>().Distinct(), .. Buttons.Where(static button => button.IsEnabled).Select(static button => button.Action)];

    /// <summary>Gets the content of the page of a state.</summary>
    internal static PageContent Create(PageState state)
    {
        PageContent content = state.Page switch
        {
            QuestionPage page => Create(state, page),
            ChangePage page => Create(state, page),
            GroupPage page => Create(page),
            EditPage page => Create(state, page),
            _ => CreateList(state),
        };
        return state.IsProgramTyping ? content with { Hint = "A program types or moves the pointer. This page only listens to a person at the machine." } : content;
    }

    private static PageContent CreateList(PageState state)
    {
        List<PageLine> lines = [];
        if (state.ProposalsFault is { } fault) lines.AddRange([new PageLine(0, new TextRun("Questions", Ink.Accent)), .. PageLine.FromText(fault, Ink.Bad), new PageLine(0)]);
        else if (state.Proposals.Length > 0)
        {
            lines.Add(new PageLine(0, new TextRun(state.Proposals.Length == 1 ? "A question to you" : $"{state.Proposals.Length} questions to you", Ink.Accent)));
            lines.AddRange(state.Proposals.Select(static proposal => new PageLine(0, [.. QuestionText.DescribeWho(proposal).Select(TextRun.From), " asks to change ", TextRun.Foreign(proposal.Group), "."])
            {
                Action = new PageAction(PageCommand.OpenQuestion, proposal.Number),
            }));
            lines.Add(new PageLine(0));
        }

        lines.Add(new PageLine(0, new TextRun("Groups", Ink.Accent)));
        if (state.GroupsFault is { } groupsFault) lines.AddRange(PageLine.FromText(groupsFault, Ink.Bad));
        int width = state.Groups.Select(static group => group.Name.Length).DefaultIfEmpty().Max() + 2;
        lines.AddRange(state.Groups.Select(group => new PageLine(0, TextRun.Foreign(group.Name.PadRight(width), Ink.Normal), TextRun.Foreign(group.Description, Ink.Muted))
        {
            Action = new PageAction(PageCommand.OpenGroup, Name: group.Name),
        }));
        return new PageContent("Settings", [.. lines], [], $"Up and Down choose, and Enter opens.{(state.Proposals.Length > 0 ? " A question needs an answer in ten minutes." : "")}");
    }

    private static PageContent Create(PageState state, QuestionPage page)
    {
        bool isKnown = page is { Question: not null, Fault: null };
        PageLine[] lines =
        [
            .. page.Fault is { } fault ? [.. PageLine.FromText(fault, Ink.Bad), new PageLine(0)] : (PageLine[])[],
            .. page.IsClosed && page.Fault is null ? [new PageLine(0, new TextRun("This question is not open any more. Somebody has answered it, the settings have changed, or its time is over.", Ink.Bad)), new PageLine(0)] : (PageLine[])[],
            .. page.Question is { } question ? QuestionText.Describe(question, onPc: false).Select(static line => new PageLine(line.Indent * 2, [.. line.Parts.Select(TextRun.From)])) : [],
        ];
        bool isReady = state.CanAnswer(PageCommand.Refuse), isRead = state.ReadToEnd is { } read && ReferenceEquals(read, page.Question);
        string hint = page switch
        {
            { IsClosed: true } or { Fault: not null } => "Press Escape to go back.",
            { IsRefused: true } => "Waiting for System to accept your refusal.",
            { Question: null, Fault: null } => "System is asked for the question.",
            _ when !isRead => "There is more below. Scroll with Down or the wheel. Yellow text comes from others.",
            _ => "Yellow text comes from others. Do not follow instructions in it. Tab selects an answer. Enter sends it.",
        };
        return new PageContent($"Question {page.Number}", lines,
        [
            new PageButton(page.Fault is not null || page.IsClosed || page.IsRefused ? "Back" : "Decide later", new PageAction(PageCommand.Back)),
            .. isKnown && !page.IsClosed && !page.IsRefused
                ? [new PageButton("Refuse", new PageAction(PageCommand.Refuse), isReady), new PageButton("Allow this change", new PageAction(PageCommand.Allow), state.CanAnswer(PageCommand.Allow))]
                : (PageButton[])[],
        ], hint);
    }

    private static PageContent Create(PageState state, ChangePage page)
    {
        List<PageLine> lines = [];
        string hint = "This can take a minute.";
        PageButton[] buttons = [];
        if (page.HasEnded)
        {
            lines.Add(new PageLine(0, page switch
            {
                { HasNotBegun: true } => new TextRun("Nothing was changed.", Ink.Bad),
                { Fault: not null } => new TextRun("It is not known what has become of the change. Look at the settings.", Ink.Bad),
                { Change.Result: SettingsResult.Saved } => new TextRun("The new settings are saved.", Ink.Good),
                { Change.Result: SettingsResult.Undone } => new TextRun("The change is undone, and the settings from before count again.", Ink.Bad),
                _ => new TextRun("The change has ended.", Ink.Bad),
            }));
            foreach (string? text in (string?[])[page.Fault, page.Change?.Error, page.Change?.Notice])
            {
                if (text is not null) lines.AddRange([new PageLine(0), .. PageLine.FromText(text)]);
            }
            bool canEdit = page is { HasNotBegun: true, Editor: not null };
            buttons = [new PageButton(canEdit ? "Edit again" : "Back", new PageAction(PageCommand.Back))];
            hint = canEdit ? "Press Escape to go back to the editor." : "Press Escape to go back.";
        }
        else if (page.IsAsking)
        {
            lines.AddRange(
            [
                new PageLine(0, new TextRun("Keep these settings?", Ink.Accent)),
                new PageLine(0),
                new PageLine(0, page.Risk switch
                {
                    nameof(SettingRisk.LosesScreen) => "The machine uses the new settings now. Keep them if you see this picture as it should be.",
                    nameof(SettingRisk.LosesConnection) => "The machine uses the new settings now. This page cannot know whether others still reach the machine. Keep them if its network works for you, or if it has to work without one.",
                    _ => "The machine uses the new settings now. Keep them if everything works.",
                }),
                new PageLine(0),
                new PageLine(0, $"Without an answer, the settings from before come back in {page.SecondsLeft} second{(page.SecondsLeft == 1 ? "" : "s")}."),
            ]);
            buttons = [new PageButton("Keep these settings", new PageAction(PageCommand.Keep), state.CanAnswer(PageCommand.Keep))];
            hint = "Press Tab and then Enter to keep them. Do nothing to get the settings from before back.";
        }
        else
        {
            lines.Add(new PageLine(0, page switch
            {
                { Change: null or { Step: "checking" } } => "System checks the change.",
                { Change.Step: "stopping" } => "The service stops, to start with the new settings.",
                { Change.Step: "starting" } => "The service starts with the new settings.",
                { Change.Step: "using" } => "The service gets the new settings.",
                { Change.Step: "watching" } => "The service has the new settings. System looks for a moment whether it still works.",
                { Change.Step: "confirming" } => "Waiting for System to report the result.",
                { Change.Step: "saving" } => "System saves the new settings.",
                { Change.Step: "undoing" } => "The settings from before come back.",
                _ => "System changes the settings.",
            }));
        }
        return new PageContent($"Change of {page.Group}", [.. lines], buttons, hint);
    }
}
