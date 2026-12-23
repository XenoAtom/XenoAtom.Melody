// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Sdk.Tests;
using XenoAtom.Melody.Tool.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The real <c>dotnet watch</c> for a service outside of the repository, <c>sample.watched</c>. The service writes a text whenever it is another one, with the number of its process.
/// </summary>
internal sealed class WatchedService : IAsyncDisposable
{
    /// <summary>
    /// The id of the service.
    /// </summary>
    public const string Id = "sample.watched";

    private static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(20), WaitTimeout = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly string _folder;
    private readonly List<(long Time, string Text)> _lines = [];

    private WatchedService(Process process, string folder) => (_process, _folder) = (process, folder);

    private string Source => Path.Combine(_folder, "Program.cs");

    /// <summary>
    /// Writes the project, and starts <c>dotnet watch</c> for the machine of the test.
    /// </summary>
    /// <param name="packages">The packages with the SDK. The project is in their folder.</param>
    /// <param name="start">Code that the service runs when it starts. It can use <c>context</c>.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    public static async Task<WatchedService> StartAsync(MelodyPackages packages, string start, CancellationToken cancellationToken)
    {
        string folder = Directory.CreateDirectory(Path.Combine(packages.Folder, "Watched")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "Watched.csproj"), $"""
            <Project Sdk="XenoAtom.Melody.Sdk/{packages.Version}">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>MelodyService</OutputType>
              </PropertyGroup>
            </Project>
            """, cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(folder, "Program.cs"), $$"""
            using System.Net;
            using System.Net.Sockets;
            using System.Text;

            return await MelodyHost.RunAsync<WatchedService>(args);

            internal interface INothing;

            [MelodyService("{{Id}}", Start = ServiceStart.Boot)]
            internal sealed class WatchedService(ServiceContext context) : IServiceStart
            {
                public async Task StartAsync(CancellationToken cancellationToken)
                {
                    {{start}}
                    _ = WorkAsync();
                }

                private async Task WorkAsync()
                {
                    string last = "";
                    while (!context.Stopping.IsCancellationRequested)
                    {
                        string text = await GetTextAsync();
                        if (text != last) context.Log.Info($"process {Environment.ProcessId} says {last = text}");
                        await Task.Delay(5, context.Stopping);
                    }
                }

                private static async Task<string> GetTextAsync()
                {
                    await Task.Yield();
                    return "one";
                }
            }
            """, cancellationToken);

        // The first build of a project also restores it, which is nothing that this test measures.
        await MelodyPackages.RunDotnetAsync(folder, ["build"], cancellationToken);
        return Start(folder);
    }

    /// <summary>
    /// Starts <c>dotnet watch</c> once more for the same project, as it is now.
    /// </summary>
    public WatchedService StartAgain() => Start(_folder);

    private static WatchedService Start(string folder)
    {
        Process process = MelodyPackages.CreateDotnet(folder, ["watch", "--non-interactive", "--no-restore"]);
        process.StartInfo.Environment[MelodyHome.Variable] = VmTestFolder.Current.Home;
        process.StartInfo.Environment["MelodyTool"] = BuiltService.GetTool();
        process.StartInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1"; // Otherwise its nodes stay after the end, and keep the pipes open.
        TerminalKey.Prepare(process.StartInfo);
        var service = new WatchedService(process, folder);
        process.OutputDataReceived += service.OnLine;
        process.ErrorDataReceived += service.OnLine;
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return service;
    }

    /// <summary>
    /// Gets everything that <c>dotnet watch</c> and the commands that it has started have written, with the seconds since the first line.
    /// </summary>
    public string Output
    {
        get
        {
            lock (_lines) return string.Join('\n', _lines.Select(line => $"{Stopwatch.GetElapsedTime(_lines[0].Time, line.Time).TotalSeconds,7:0.000} {line.Text}"));
        }
    }

    /// <summary>
    /// Changes the source, and waits until a line has a text.
    /// </summary>
    /// <param name="old">A text in the source.</param>
    /// <param name="replacement">The new one.</param>
    /// <param name="text">What the line has. The lines from before the change do not count.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The line, and the time since the file was saved.</returns>
    public async Task<(string Line, TimeSpan Time)> ChangeAsync(string old, string replacement, string text, CancellationToken cancellationToken)
    {
        string source = await File.ReadAllTextAsync(Source, cancellationToken);
        Assert.Contains(old, source);
        int first;
        lock (_lines) first = _lines.Count;
        await File.WriteAllTextAsync(Source, source.Replace(old, replacement, StringComparison.Ordinal), cancellationToken);
        long saved = Stopwatch.GetTimestamp();
        lock (_lines) _lines.Add((saved, $"-- The test has saved a change, and waits for '{text}'."));
        (long time, string line) = await WaitAsync(text, first + 1, cancellationToken);
        return (line, Stopwatch.GetElapsedTime(saved, time));
    }

    /// <summary>
    /// Waits until a line has a text.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The first such line.</returns>
    public async Task<string> WaitForAsync(string text, CancellationToken cancellationToken) => (await WaitAsync(text, 0, cancellationToken)).Text;

    /// <summary>
    /// Gets the lines that have a text.
    /// </summary>
    public string[] GetLines(string text)
    {
        lock (_lines) return [.. _lines.Select(static line => line.Text).Where(line => line.Contains(text, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Ends <c>dotnet watch</c> with all that it has started.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        using (_process)
        {
            _process.Kill(entireProcessTree: true);

            // It also waits for the end of both pipes, which each process has that was started below it.
            using var timeout = new CancellationTokenSource(EndTimeout);
            await _process.WaitForExitAsync(timeout.Token);
        }
    }

    private async Task<(long Time, string Text)> WaitAsync(string text, int first, CancellationToken cancellationToken)
    {
        long start = Stopwatch.GetTimestamp();
        for (int i = first; ;)
        {
            bool hasEnded = _process.HasExited;
            lock (_lines)
            {
                for (; i < _lines.Count; i++)
                {
                    if (_lines[i].Text.Contains(text, StringComparison.Ordinal)) return _lines[i];
                }
            }
            Assert.IsFalse(hasEnded, $"dotnet watch has ended without '{text}':\n{Output}");
            Assert.IsLessThan(WaitTimeout * VmRun.Current.TimeoutFactor, Stopwatch.GetElapsedTime(start), $"'{text}' has not come:\n{Output}");
            await Task.Delay(5, cancellationToken);
        }
    }

    private void OnLine(object sender, DataReceivedEventArgs line)
    {
        if (line.Data is null) return;
        lock (_lines) _lines.Add((Stopwatch.GetTimestamp(), line.Data));
    }
}
