// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Tool;

namespace XenoAtom.Melody.SettingsApp;

// The values of a group. The names and the descriptions are from its service, and nothing on this page needs an answer.
internal sealed partial record PageContent
{
    private static PageContent Create(GroupPage page)
    {
        List<PageLine> lines = [];
        if (page.Fault is { } fault) lines.AddRange(PageLine.FromText(fault, Ink.Bad));
        else if (page.State is not { } state) lines.Add(new PageLine(0, "System is asked for the values."));
        else
        {
            if (page.Schema is { } schema) lines.Add(new PageLine(0, TextRun.Foreign(schema.Description, Ink.Muted)));
            if (state.IsUncertain) lines.Add(new PageLine(0, new TextRun("System cannot verify the saved settings.", Ink.Bad)));
            else lines.Add(new PageLine(0, state.Revision == 0 ? "This machine has not changed anything." : $"This is version {state.Revision} of what this machine sets."));
            if (state.Trial is { } trial) lines.Add(new PageLine(0, TextRun.Foreign(trial.For ?? trial.By), " tries other settings now."));
            if (state.Notice is { } notice) lines.AddRange(PageLine.FromText(notice, Ink.Accent));
            if (state.Problems.Length > 0)
            {
                lines.Add(new PageLine(0));
                lines.Add(new PageLine(0, new TextRun("This does not count:", Ink.Bad)));
                lines.AddRange(state.Problems.SelectMany(static problem => PageLine.FromText(problem.ToString(), Ink.Bad)));
            }

            // What the schema does not know is there too, without a description.
            string[] names = state.IsUncertain ? [] : [.. page.Schema?.Root.Members.Where(static member => member.ReplacedBy is null).Select(static member => member.Name) ?? []];
            foreach (string name in names.Union(state.Values.Select(static value => GetSetting(value.Path)))) lines.AddRange([new PageLine(0), .. CreateSetting(page.Schema?.Root.Find(name), name, [.. state.Values.Where(value => GetSetting(value.Path) == name)])]);
        }
        return new PageContent(page.Group, [.. lines], [new PageButton("Back", new PageAction(PageCommand.Back))], "Press Escape to go back.");

        static string GetSetting(string path) => SettingPath.Parse(path)?[0] ?? path;
    }

    private static IEnumerable<PageLine> CreateSetting(SettingMember? setting, string name, SettingValue[] values)
    {
        // An entry of a dictionary has a value for each of its members.
        bool isSimple = values.Length == 1 && SettingPath.Parse(values[0].Path) is null or { Length: 1 };
        yield return new PageLine(0, [TextRun.Foreign(QuestionText.DescribePath(name), Ink.Accent), .. isSimple ? Describe(values[0]) : values.Length == 0 ? [": nothing"] : (TextRun[])[]]);
        if (!isSimple)
        {
            foreach (SettingValue value in values) yield return new PageLine(2, [TextRun.Foreign(QuestionText.DescribePath(value.Path), Ink.Normal), .. Describe(value)]);
        }
        if (setting is not null) yield return new PageLine(2, TextRun.Foreign(setting.Type.Description, Ink.Muted));

        static TextRun[] Describe(SettingValue value) => [": ", TextRun.Foreign(QuestionText.FindPassword(value.Value) ?? value.Value, Ink.Normal), new TextRun(", from: ", Ink.Muted), TextRun.Foreign(value.Source, Ink.Muted)];
    }
}
