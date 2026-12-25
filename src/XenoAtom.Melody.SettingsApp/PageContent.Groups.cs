// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.SettingsApp;

// The values of a group, and the editor of one setting. The names and the descriptions are from the service.
internal sealed partial record PageContent
{
    private static PageContent Create(GroupPage page)
    {
        List<PageLine> lines = [];
        string? obstacle = SettingEditor.FindObstacle(page);
        if (page.Fault is { } fault) lines.AddRange(PageLine.FromText(fault, Ink.Bad));
        else if (page.State is not { } state) lines.Add(new PageLine(0, "System is asked for the values."));
        else
        {
            if (page.Schema is { } schema) lines.Add(new PageLine(0, TextRun.Foreign(schema.Description, Ink.Muted)));
            if (state.IsUncertain) lines.Add(new PageLine(0, new TextRun("System cannot verify the saved settings.", Ink.Bad)));
            else lines.Add(new PageLine(0, state.Revision == 0 ? "This machine has not changed anything." : $"This is version {state.Revision} of what this machine sets."));
            if (state.Trial is { } trial) lines.Add(new PageLine(0, TextRun.Foreign(trial.For ?? trial.By), " tries other settings now."));
            if (state.Notice is { } notice) lines.AddRange(PageLine.FromText(notice, Ink.Accent));
            if (obstacle is { Length: > 0 }) lines.Add(new PageLine(0, TextRun.Foreign(obstacle, Ink.Accent)));
            if (state.Problems.Length > 0)
            {
                lines.Add(new PageLine(0));
                lines.Add(new PageLine(0, new TextRun("This does not count:", Ink.Bad)));
                lines.AddRange(state.Problems.SelectMany(static problem => PageLine.FromText(problem.ToString(), Ink.Bad)));
            }

            // What the schema does not know is there too, without a description.
            string[] names = state.IsUncertain ? [] : [.. page.Schema?.Root.Members.Where(static member => member.ReplacedBy is null).Select(static member => member.Name) ?? []];
            foreach (string name in names.Union(state.Values.Select(static value => GetSetting(value.Path))))
            {
                SettingMember? setting = page.Schema?.Root.Find(name);
                SettingValue[] values = [.. state.Values.Where(value => GetSetting(value.Path) == name)];
                string? reason = setting is null ? null : SettingEditor.FindObstacle(setting, page.Schema!, state);
                lines.AddRange([new PageLine(0), .. CreateSetting(setting, name, values, reason, obstacle is null)]);
            }
        }
        bool canEdit = lines.Exists(static line => line.Action is not null);
        return new PageContent(page.Group, [.. lines], [new PageButton("Back", new PageAction(PageCommand.Back))], $"{(canEdit ? "Up and Down choose a setting, and Enter changes it. Page Down shows more. " : string.Empty)}Press Escape to go back.");

        static string GetSetting(string path) => SettingPath.Parse(path)?[0] ?? path;
    }

    private static IEnumerable<PageLine> CreateSetting(SettingMember? setting, string name, SettingValue[] values, string? obstacle, bool canEdit)
    {
        // An entry of a dictionary has a value for each of its members.
        bool isSimple = values.Length == 1 && SettingPath.Parse(values[0].Path) is null or { Length: 1 };
        yield return new PageLine(0, [TextRun.Foreign(QuestionText.DescribePath(name), Ink.Accent), .. isSimple ? Describe(values[0]) : values.Length == 0 ? [": nothing"] : (TextRun[])[]])
        {
            Action = canEdit && setting is not null && obstacle is null ? new PageAction(PageCommand.OpenEditor, Name: name) : null,
        };
        if (!isSimple)
        {
            foreach (SettingValue value in values) yield return new PageLine(2, [TextRun.Foreign(QuestionText.DescribePath(value.Path), Ink.Normal), .. Describe(value)]);
        }
        if (setting is not null) yield return new PageLine(2, TextRun.Foreign(setting.Type.Description, Ink.Muted));
        if (canEdit && obstacle is not null) yield return new PageLine(2, TextRun.Foreign(obstacle, Ink.Muted));
    }

    /// <summary>Writes a value and its source. The words for a password have brackets and the color of <c>, from:</c>, so that nobody takes them for its text.</summary>
    private static TextRun[] Describe(SettingValue value, Ink ink = Ink.Normal) =>
        [": ", QuestionText.FindPassword(value.Value) is { } password ? new TextRun($"({password})", Ink.Muted) : TextRun.Foreign(value.Value, ink), new TextRun(", from: ", Ink.Muted), TextRun.Foreign(value.Source, Ink.Muted)];

    private static PageContent Create(PageState state, EditPage page)
    {
        const string Back = "Press Escape to go back.";
        List<PageLine> lines = [new PageLine(0, TextRun.Foreign(QuestionText.DescribePath(page.Name)), " of ", TextRun.Foreign(page.Group)), new PageLine(0)];
        var cancel = new PageButton("Cancel", new PageAction(PageCommand.Back));
        if (page.Fault is { } fault) return new PageContent("Change a setting", [.. lines, .. PageLine.FromText(fault, Ink.Bad)], [cancel], Back);
        if (page.State is not { } values) return new PageContent("Change a setting", [.. lines, new PageLine(0, "System is asked for the values.")], [cancel], Back);

        // Something else can have changed since the editor is open.
        string? obstacle = SettingEditor.FindObstacle(page) ?? (page.Setting is { } known ? SettingEditor.FindObstacle(known, page.Schema!, values) : "The service does not have this setting any more.");
        if (obstacle is not null) return new PageContent("Change a setting", [.. lines, new PageLine(0, TextRun.Foreign(obstacle.Length > 0 ? obstacle : "System accepts no change of this group now.", Ink.Bad))], [cancel], Back);

        SettingMember setting = page.Setting!;
        SettingNode type = setting.Type;
        bool isPassword = type.Shape == SettingShape.Secret, isSet = SettingEditor.IsSet(setting, values);
        lines.Add(new PageLine(0, TextRun.Foreign(type.Description)));
        lines.Add(new PageLine(0, ["Now", .. SettingEditor.Find(setting, values) is { } value ? Describe(value, Ink.Foreign) : [": nothing"]]));
        if (setting.BelongsTo.Length > 0) lines.Add(new PageLine(0, "It is for: ", TextRun.Foreign(string.Join(", ", setting.BelongsTo.Select(name => $"{QuestionText.DescribePath(name)} {SettingEditor.Find(page.Schema!.Root.Find(name)!, values)?.Value ?? "nothing"}")))));
        SettingRisk risk = state.GetRisk(page);
        if (risk != SettingRisk.None) lines.Add(new PageLine(0, QuestionText.DescribeRisk(risk.ToString(), onPc: false)));
        if (isSet) lines.Add(new PageLine(0, new TextRun("Reset removes what this machine sets. Then the value of the image or the default counts.", Ink.Muted)));
        lines.Add(new PageLine(0));

        SettingChoice[] choices = SettingEditor.GetChoices(type);
        if (choices.Length > 0)
        {
            lines.AddRange(choices.Select(choice => new PageLine(0, page.Texts is [var chosen] && chosen == choice.Name ? "(x) " : "( ) ",
                TextRun.Foreign(choice.Name), choice.Name.Length > 0 && choice.Description.Length > 0 ? "  " : string.Empty, TextRun.Foreign(choice.Description))
            {
                Action = new PageAction(PageCommand.Choose, Name: choice.Name),
            }));
        }
        else
        {
            if (SettingEditor.Describe(type) is { Length: > 0 } possible) lines.Add(new PageLine(0, new TextRun(possible, Ink.Muted)));
            if (isPassword)
            {
                lines.Add(new PageLine(0, "System saves a password on the disk of this machine, which is not encrypted: whoever takes the disk can read it."));
                lines.Add(new PageLine(0, new TextRun("This page shows nothing of what you type, and also not how much it is.", Ink.Muted)));
            }
            for (int i = 0; i < (isPassword ? PasswordInput.Fields : page.Texts.Length); i++)
            {
                // The page shows the settings of the other change while one runs, so it is not known what a password would be for.
                PageAction? action = isPassword && values.Trial is not null ? null : new PageAction(PageCommand.Type, i);
                string name = (isPassword, i) switch { (true, 0) => "Password: ", (true, _) => "Again:    ", _ => "> " };
                lines.Add(new PageLine(0, name, TextRun.Field(isPassword ? string.Empty : page.Texts[i]), new TextRun(action is not null && state.Selected == action ? "_" : string.Empty, Ink.Accent)) { Action = action });
            }
        }
        if (page.Problem is { } problem) lines.AddRange([new PageLine(0), .. PageLine.FromText(problem, Ink.Bad)]);

        string hint = values.Trial is not null ? "Another change of this group runs now. Wait until it has ended."
            : choices.Length > 0 ? "Up and Down choose, and Enter takes a value. Save changes the setting."
            : state.Selected is { Command: PageCommand.Type } ? "Type the value. Enter goes on. Save changes the setting."
            : "Tab goes to the next field or button. Save changes the setting.";
        return new PageContent("Change a setting", [.. lines],
        [
            new PageButton("Save", new PageAction(PageCommand.Save), state.CanAnswer(PageCommand.Save)),
            .. isSet ? [new PageButton("Reset", new PageAction(PageCommand.Reset), state.CanAnswer(PageCommand.Reset))] : (PageButton[])[],
            cancel,
        ], hint);
    }
}
