// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// How somebody has left the <see cref="RescueConsole"/>.
/// </summary>
public enum RescueAction
{
    /// <summary>Try the normal system again.</summary>
    Retry,

    /// <summary>Start the generation that was chosen by going back.</summary>
    GenerationSelected,

    /// <summary>Restart the machine, also to start the other copy of the system.</summary>
    Reboot,

    /// <summary>Switch the machine off.</summary>
    PowerOff,

    /// <summary>Nobody can type any more, or PID 1 ends.</summary>
    Exit,
}

/// <summary>
/// The console of PID 1, for the case that nothing else runs: neither a generation of the machine nor the rescue mode of the image. It needs no file of the disk or the image.
/// </summary>
public sealed class RescueConsole
{
    internal const string Prompt = "melody-rescue> ";

    private const string Line = "============================================================";

    private static readonly Logger Log = LogManager.GetLogger("console");

    private readonly TextReader _input;
    private readonly TextWriter _output;
    private readonly Func<string> _getStatus;
    private readonly Func<(RescueAction? Next, string Message)> _rollBack;
    private readonly Func<bool, string?> _getLog;

    /// <summary>
    /// Initializes a new <see cref="RescueConsole"/>.
    /// </summary>
    /// <param name="input">What somebody types.</param>
    /// <param name="output">The screen.</param>
    /// <param name="getStatus">Gets the answer to <c>status</c>.</param>
    /// <param name="rollBack">Goes back to an earlier system. It returns how the console ends, or <see langword="null"/> when there is none.</param>
    /// <param name="getLog">Gets the log of this boot, or only its warnings. Without one, the console shows what PID 1 has in its memory.</param>
    public RescueConsole(TextReader input, TextWriter output, Func<string> getStatus, Func<(RescueAction? Next, string Message)> rollBack, Func<bool, string?> getLog)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(getStatus);
        ArgumentNullException.ThrowIfNull(rollBack);
        ArgumentNullException.ThrowIfNull(getLog);

        _input = input;
        _output = output;
        _getStatus = getStatus;
        _rollBack = rollBack;
        _getLog = getLog;
    }

    /// <summary>Gets or sets what to do each time before the console waits for a command.</summary>
    internal Action? BeforeInput { get; init; }

    /// <summary>Gets or sets what waits for a command.</summary>
    internal Func<Task<string?>, Task<string?>> WaitForInput { get; init; } = static read => read;

    /// <summary>
    /// Answers commands until somebody leaves the console.
    /// </summary>
    /// <param name="reason">Why the console is open.</param>
    /// <param name="cancellationToken">Ends the console.</param>
    /// <returns>What comes next.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<RescueAction> RunAsync(string reason, CancellationToken cancellationToken = default)
    {
        await WriteAsync($"""
            {Line}
            MELODY OS - CONSOLE OF PID 1
            Reason: {reason}
            Commands: status | log | rollback | retry | reboot | poweroff | help
            {Line}
            """).ConfigureAwait(false);

        while (true)
        {
            BeforeInput?.Invoke();
            await _output.WriteAsync(Prompt).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Reading from the console blocks its thread, also when the machine has to end.
            string? line = await WaitForInput(Task.Run(_input.ReadLine, CancellationToken.None).WaitAsync(cancellationToken)).ConfigureAwait(false);
            if (line is null) return RescueAction.Exit;
            string[] command = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (command.Length == 0) continue;
            try
            {
                (RescueAction? next, string answer) = Execute(command);
                await WriteAsync(answer).ConfigureAwait(false);
                if (next is { } action) return action;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, $"The command '{command[0]}' has failed.");
                await WriteAsync($"The command has failed: {ex.Message}").ConfigureAwait(false);
            }
        }
    }

    private async Task WriteAsync(string text)
    {
        await _output.WriteLineAsync(text).ConfigureAwait(false);
        await _output.FlushAsync().ConfigureAwait(false);
    }

    private (RescueAction? Next, string Answer) Execute(string[] command)
    {
        switch (command[0].ToLowerInvariant())
        {
            case "status":
                return (null, _getStatus());
            case "log":
                bool warningsOnly = command is [_, var filter] && filter.Equals("warnings", StringComparison.OrdinalIgnoreCase);
                if (command.Length > 1 && !warningsOnly) return (null, "Usage: log [warnings]. This console only shows the log of this boot.");
                return (null, _getLog(warningsOnly) ?? SystemLog.FormatRecent(100));
            case "rollback":
                return _rollBack();
            case "retry":
                return (RescueAction.Retry, "Trying the normal system again.");
            case "reboot":
                return (RescueAction.Reboot, "Restarting the machine.");
            case "poweroff":
                return (RescueAction.PowerOff, "Switching the machine off.");
            case "help":
                return (null, """
                      status          Shows the generations, their failures, and the kernel
                      log [warnings]  Shows the latest messages of this boot: PID 1, System, the services and the kernel
                      rollback        Goes back to the previous generation, or restarts with the other copy of the system
                      retry           Tries the normal system again
                      reboot          Restarts the machine
                      poweroff        Switches the machine off
                    """);
            default:
                return (null, $"There is no command '{command[0]}'. 'help' shows all.");
        }
    }
}
