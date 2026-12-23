// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The serial console of a virtual machine. Its text comes from the file that QEMU writes, so nothing is lost before a test reads it.
/// </summary>
/// <remarks>One test uses it, one call at a time.</remarks>
public sealed class VmConsole : IAsyncDisposable
{
    /// <summary>
    /// What the console of PID 1 shows when it waits for a command.
    /// </summary>
    internal const string Prompt = "melody-rescue> ";

    private const string KernelPanic = "Kernel panic";
    private const int ShownLineCount = 60;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(25);

    private readonly string _logPath;
    private readonly Settings _settings;
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private long _fileOffset;
    private string _text = "";
    private int _position;
    private Stream? _input;
    private Task _drain = Task.CompletedTask;

    internal VmConsole(string logPath, Settings settings)
    {
        _logPath = logPath;
        _settings = settings;
    }

    /// <summary>
    /// Gets everything that the machine wrote until now, with <c>\n</c> at the end of a line.
    /// </summary>
    public string Text
    {
        get
        {
            ReadLog();
            return _text;
        }
    }

    /// <summary>
    /// Waits until the console shows a text after the place of the last match. So a second wait for the same text means its next occurrence.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="timeout">How long to wait. Defaults to 60 seconds. Six times longer when the processor is emulated.</param>
    /// <exception cref="AssertFailedException">The time is over, QEMU ended or the kernel panicked. The message has the last lines of the console.</exception>
    public Task WaitForAsync(string text, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        return WaitForTextAsync(text, timeout, _settings.CancellationToken);
    }

    /// <summary>
    /// Waits until the console matches a pattern after the place of the last match.
    /// </summary>
    /// <param name="pattern">The pattern. The last line can still be incomplete, so end it with a text that follows the captured one.</param>
    /// <param name="timeout">How long to wait, as in <see cref="WaitForAsync(string, TimeSpan?)"/>.</param>
    /// <returns>The match.</returns>
    /// <exception cref="AssertFailedException">The time is over, QEMU ended or the kernel panicked. The message has the last lines of the console.</exception>
    public async Task<Match> WaitForAsync(Regex pattern, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        var match = Match.Empty;
        await WaitAsync($"/{pattern}/", timeout, () => (match = pattern.Match(_text, _position)).Success ? match.Index + match.Length : null, _settings.CancellationToken);
        return match;
    }

    /// <summary>
    /// Types a command in the console of PID 1, after a wait for its prompt, and waits for the next prompt.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="timeout">The deadline for connecting, typing and waiting for the reply, scaled as in <see cref="WaitForAsync(string, TimeSpan?)"/>.</param>
    /// <returns>What the command wrote.</returns>
    /// <exception cref="AssertFailedException">The time is over, QEMU ended or the kernel panicked. The message has the last lines of the console.</exception>
    public async Task<string> RunAsync(string command, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ThrowIfEnded();
        var start = _position;
        var limit = GetTimeout(timeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_settings.CancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            await TypeAsync(command + "\n", deadline.Token);
            await WaitForTextAsync(Prompt, timeout, deadline.Token);
        }
        catch (OperationCanceledException) when (!_settings.CancellationToken.IsCancellationRequested)
        {
            throw Fail($"The command '{command}' did not finish within {limit.TotalSeconds:0} s.");
        }

        // The terminal shows what was typed.
        var answer = _text[start..(_position - Prompt.Length)];
        return answer.StartsWith(command + "\n", StringComparison.Ordinal) ? answer[(command.Length + 1)..] : answer;
    }

    /// <summary>
    /// Types a command that leaves the console of PID 1, such as <c>retry</c>, after a wait for its prompt. No prompt follows it.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <exception cref="AssertFailedException">QEMU ended. The message has the last lines of the console.</exception>
    public async Task LeaveAsync(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ThrowIfEnded();
        await TypeAsync(command + "\n", _settings.CancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_input is null) return;
        await _input.DisposeAsync();
        _input = null;
        await _drain;
    }

    /// <summary>
    /// Fails with the last lines of the console when QEMU has ended.
    /// </summary>
    internal void ThrowIfEnded()
    {
        if (DescribeEnd() is { } end) throw new AssertFailedException(end);
    }

    /// <summary>
    /// Returns why QEMU has ended, with the end of the console, or <see langword="null"/> while it runs.
    /// </summary>
    internal string? DescribeEnd() => _settings.WhyEnded() is { } reason ? Describe(reason) : null;

    /// <summary>
    /// Returns the end of the console for the message of a failure.
    /// </summary>
    internal string LastLines()
    {
        var lines = Text.TrimEnd().Split('\n');
        var shown = lines.Length > ShownLineCount ? lines[^ShownLineCount..] : lines;
        return $"--- the last {shown.Length} of {lines.Length} lines of {_logPath} ---{Environment.NewLine}{string.Join(Environment.NewLine, shown)}{Environment.NewLine}---";
    }

    private TimeSpan GetTimeout(TimeSpan? timeout) => (timeout ?? TimeSpan.FromSeconds(60)) * _settings.TimeoutFactor;

    private Task WaitForTextAsync(string text, TimeSpan? timeout, CancellationToken cancellationToken)
        => WaitAsync($"'{text}'", timeout, () => _text.IndexOf(text, _position, StringComparison.Ordinal) is >= 0 and var index ? index + text.Length : null, cancellationToken);

    private async Task WaitAsync(string what, TimeSpan? timeout, Func<int?> findEnd, CancellationToken cancellationToken)
    {
        var limit = GetTimeout(timeout);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            // Asked before the read: what QEMU wrote before it ended is then part of the text.
            var ended = _settings.WhyEnded();
            var isOver = clock.Elapsed > limit;
            ReadLog();

            var end = findEnd();
            if (!_settings.ExpectPanic && _text.IndexOf(KernelPanic, _position, StringComparison.Ordinal) is >= 0 and var panic && (end is null || panic < end))
                throw Fail($"The kernel panicked before the console showed {what}.");
            if (end is not null)
            {
                _position = end.Value;
                return;
            }

            if (ended is not null) throw Fail($"{ended} The console did not show {what} before.");
            if (isOver) throw Fail($"The console did not show {what} within {limit.TotalSeconds:0} s.");
            await Task.Delay(PollInterval, cancellationToken);
        }
    }

    private AssertFailedException Fail(string reason) => new(Describe(reason));

    private string Describe(string reason) => $"{reason}{Environment.NewLine}{LastLines()}";

    private async Task TypeAsync(string text, CancellationToken cancellationToken)
    {
        if (_input is null)
        {
            _input = await _settings.ConnectInputAsync(cancellationToken);
            _drain = DrainAsync(_input);
        }

        await _input.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    // QEMU sends the output to the socket too, and stops the machine when nobody reads it.
    private static async Task DrainAsync(Stream stream)
    {
        try
        {
            await stream.CopyToAsync(Stream.Null);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The end of the machine or of the test.
        }
    }

    private void ReadLog()
    {
        if (!File.Exists(_logPath)) return;
        using var file = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var length = file.Length - _fileOffset;
        if (length <= 0) return;

        var bytes = new byte[length];
        file.Position = _fileOffset;
        var count = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        _fileOffset += count;
        var characters = new char[Encoding.UTF8.GetMaxCharCount(count)];
        var characterCount = _decoder.GetChars(bytes, 0, count, characters, 0);
        _text += new string(characters, 0, characterCount).Replace("\r", "", StringComparison.Ordinal);
    }

    /// <summary>
    /// What a console needs from its machine.
    /// </summary>
    internal sealed record Settings
    {
        /// <summary>Returns why QEMU does not run any more, or <see langword="null"/> when it runs.</summary>
        public required Func<string?> WhyEnded { get; init; }

        /// <summary>Connects to the input of the serial port.</summary>
        public required Func<CancellationToken, Task<Stream>> ConnectInputAsync { get; init; }

        /// <summary>Whether <c>Kernel panic</c> is a text like any other.</summary>
        public bool ExpectPanic { get; init; }

        /// <summary>By what each timeout is multiplied.</summary>
        public int TimeoutFactor { get; init; } = 1;

        /// <summary>Ends a wait.</summary>
        public CancellationToken CancellationToken { get; init; }
    }
}
