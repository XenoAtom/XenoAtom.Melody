// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.RegularExpressions;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Where a service has spent its time.</summary>
/// <param name="File">The trace, on this PC.</param>
/// <param name="Length">Its length in bytes.</param>
/// <param name="Functions">The functions with the most time of their own, the first one with the most.</param>
internal sealed record RecordedTrace(string File, long Length, TraceFunction[] Functions);

/// <summary>The time of a function, in percent of the time of all threads.</summary>
/// <param name="Name">Its name, as the trace has it. A long one is cut.</param>
/// <param name="Exclusive">The time in the function itself.</param>
/// <param name="Inclusive">The time in it and in all that it has called.</param>
internal sealed record TraceFunction(string Name, double Exclusive, double Inclusive);

/// <summary>Uses the program <c>dotnet-trace</c> of this PC. It is never installed from here.</summary>
internal sealed partial class DotnetTrace
{
    /// <summary>The environment variable that names the program, or its <c>dotnet-trace.dll</c>, when it is not where a global tool is.</summary>
    public const string Variable = "MELODY_DOTNET_TRACE";

    private const int MaxFunctions = 20, MaxLines = 10;

    private const string Install = "dotnet tool install --global dotnet-trace";

    /// <summary>How long the program can take for its start, for the names of all methods at the end, and for the report.</summary>
    private static readonly TimeSpan s_extraTime = TimeSpan.FromSeconds(90);

    private readonly string _program;
    private readonly string[] _firstArguments;

    private DotnetTrace(string program, params string[] firstArguments) => (_program, _firstArguments) = (program, firstArguments);

    /// <summary>Finds the program.</summary>
    /// <exception cref="MelodyDeviceException">This PC does not have it.</exception>
    public static DotnetTrace Find() => Find(Environment.GetEnvironmentVariable(Variable),
        [.. (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools")]);

    /// <summary>Finds the program at the place of <see cref="Variable"/>, or else in the first of some folders that has it.</summary>
    internal static DotnetTrace Find(string? path, string[] folders)
    {
        if (!string.IsNullOrEmpty(path))
        {
            if (!File.Exists(path)) throw new MelodyDeviceException($"The environment variable {Variable} names '{path}', which does not exist.", $"Correct it, or remove it and install the program with '{Install}'.");
            return Path.GetExtension(path) == ".dll" ? new DotnetTrace("dotnet", "exec", path) : new DotnetTrace(path);
        }

        // Windows would look into the current folder first, which can be one with the files of somebody else.
        string name = OperatingSystem.IsWindows() ? "dotnet-trace.exe" : "dotnet-trace";
        string? program = folders.Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, name)).FirstOrDefault(File.Exists);
        return program is not null ? new DotnetTrace(program) : throw new MelodyDeviceException("The program dotnet-trace is not installed on this PC.", $"Install it with '{Install}'. Then try again.");
    }

    /// <summary>Records what a service does, and finds the functions with the most time.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="service">The id of the service, which has diagnostics.</param>
    /// <param name="time">How long it records.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <exception cref="MelodyDeviceException">It did not work.</exception>
    public async Task<RecordedTrace> RunAsync(MelodyDevice device, string service, TimeSpan time, CancellationToken cancellationToken)
    {
        string folder = Directory.CreateDirectory(Path.Combine(MelodyHome.Folder, "traces")).FullName;
        string name = $"{device.Name}.{UnsafeCharacter.Replace(service, "_")}-{DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}", file = Path.Combine(folder, $"{name}.nettrace");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(time + s_extraTime);
        try
        {
            MelodyDeviceException? refusal = null;
            // A port of its own: the person at this PC can have opened the one with the usual name.
            await using (DiagnosticPort port = device.OpenDiagnosticPort(service, name, error => refusal = error))
            {
                try
                {
                    await RunAsync(["collect", "--diagnostic-port", port.ToolOption, "--duration", time.ToString(@"dd\:hh\:mm\:ss", CultureInfo.InvariantCulture), "--output", file], folder, limit.Token);
                }
                catch (MelodyDeviceException) when (refusal is not null)
                {
                    throw refusal;
                }
            }
            List<string> report = await RunAsync(["report", file, "topN", "--number", $"{MaxFunctions}"], folder, limit.Token);
            return new RecordedTrace(file, new FileInfo(file).Length, ReadReport(report));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MelodyDeviceException($"dotnet-trace did not end in {(time + s_extraTime).TotalSeconds:0} seconds.", $"'melody services why {service}' tells whether the service still runs. Then try again, with a shorter time.", exception);
        }
        finally
        {
            File.Delete($"{file}.etlx"); // The report has made it.
        }
    }

    /// <summary>Reads the table of <c>dotnet-trace report topN</c>. A function without time of its own is in it only when there are few others.</summary>
    internal static TraceFunction[] ReadReport(IEnumerable<string> lines) => [.. lines.Select(static line => ReportLine.Match(line)).Where(static match => match.Success)
        .Select(static match => new TraceFunction(ToolText.Clean(match.Groups["name"].Value), GetPercent(match.Groups["exclusive"]), GetPercent(match.Groups["inclusive"])))
        .Where(static function => function.Exclusive > 0)];

    private static double GetPercent(Group group) => double.Parse(group.ValueSpan, CultureInfo.InvariantCulture);

    private async Task<List<string>> RunAsync(string[] arguments, string folder, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        int exitCode = await ChildProgram.RunAsync(_program, [.. _firstArguments, .. arguments], folder, line =>
        {
            lock (lines) lines.Add(line);
        }, $"Install it again with '{Install}'.", cancellationToken);
        lock (lines)
        {
            return exitCode == 0 ? lines : throw new MelodyDeviceException($"dotnet-trace {arguments[0]} has failed with the exit code {exitCode}:\n{string.Join('\n', lines.TakeLast(MaxLines))}",
                "Check that the service still runs, and try again. A version of dotnet-trace that is older than the .NET of the machine can fail too: 'dotnet tool update --global dotnet-trace'.");
        }
    }

    [GeneratedRegex(@"^\s*\d+\.\s+(?<name>\S.*?)\s+(?<inclusive>\d+(\.\d+)?)%\s+(?<exclusive>\d+(\.\d+)?)%\s*$", RegexOptions.ExplicitCapture)]
    private static partial Regex ReportLine { get; }

    [GeneratedRegex("[^A-Za-z0-9.-]")]
    private static partial Regex UnsafeCharacter { get; }
}
