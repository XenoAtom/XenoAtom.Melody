// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.RegularExpressions;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// One test in the console of <see cref="LinuxTestImage"/>.
/// </summary>
/// <param name="Outcome"><c>Passed</c>, <c>Failed</c> or <c>Skipped</c>.</param>
/// <param name="Name">The name of the test.</param>
/// <param name="Details">The lines below: the message, the stack and the output.</param>
internal sealed record LinuxTestResult(string Outcome, string Name, string Details);

/// <summary>
/// The results of one test project in the console of <see cref="LinuxTestImage"/>.
/// </summary>
/// <param name="Project">The name of the project.</param>
/// <param name="ExitCode">The exit code of <c>dotnet test</c>, or <see langword="null"/> when it did not end.</param>
/// <param name="Results">The tests.</param>
/// <param name="Text">What the project wrote.</param>
internal sealed partial record LinuxTestReport(string Project, int? ExitCode, IReadOnlyList<LinuxTestResult> Results, string Text)
{
    /// <summary>
    /// Gets whether the project ran to its end, and <see cref="Results"/> has all of its tests.
    /// </summary>
    public bool IsComplete => ExitCode == (Count("Failed") > 0 ? 1 : 0) && Results.Count > 0 && Text.Contains($"\nTotal tests: {Results.Count}\n", StringComparison.Ordinal);

    /// <summary>
    /// Counts the tests with an outcome.
    /// </summary>
    public int Count(string outcome) => Results.Count(result => result.Outcome == outcome);

    /// <summary>
    /// Reads the results of a project.
    /// </summary>
    /// <param name="console">The text of the console.</param>
    /// <param name="project">The name of the project.</param>
    public static LinuxTestReport Read(string console, string project)
    {
        var startMarker = $"melody-tests: {project} start\n";
        var start = console.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0) return new LinuxTestReport(project, null, [], "");

        var text = console[(start + startMarker.Length)..];
        var end = Regex.Match(text, $"^melody-tests: {Regex.Escape(project)} exit=(\\d+)$", RegexOptions.Multiline);
        if (end.Success) text = text[..end.Index];

        var headers = ResultHeader().Matches(text);
        var results = new List<LinuxTestResult>(headers.Count);
        for (var index = 0; index < headers.Count; index++)
        {
            var header = headers[index];
            var detailsStart = header.Index + header.Length;
            var detailsEnd = index + 1 < headers.Count ? headers[index + 1].Index : text.Length;
            results.Add(new LinuxTestResult(header.Groups[1].Value, header.Groups[2].Value, text[detailsStart..detailsEnd].Trim('\n')));
        }

        return new LinuxTestReport(project, end.Success ? int.Parse(end.Groups[1].Value, CultureInfo.InvariantCulture) : null, results, text);
    }

    // "  Passed Name [12 ms]", as the console logger of VSTest writes it.
    [GeneratedRegex(@"^  (Passed|Failed|Skipped) (.+) \[[^\]\n]*\]$", RegexOptions.Multiline)]
    private static partial Regex ResultHeader();
}
