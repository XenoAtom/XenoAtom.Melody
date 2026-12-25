// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>The options that most commands have.</summary>
internal sealed class ToolOptions
{
    public string? Device { get; set; }

    public bool IsJson { get; set; }

    public bool IsForced { get; set; }
}

/// <summary>One run of a command. Several threads can write at the same time.</summary>
/// <param name="output">Gets the result.</param>
/// <param name="error">Gets the errors, and what a person reads meanwhile.</param>
/// <param name="answers">Gives what a person answers, or <see langword="null"/> when nobody is there.</param>
/// <param name="options">The options.</param>
/// <param name="cancellationToken">Ends the command.</param>
internal sealed class ToolRun(TextWriter output, TextWriter error, TextReader? answers, ToolOptions options, CancellationToken cancellationToken) : IAsyncDisposable
{
    private readonly Lock _gate = new();

    /// <summary>Gets the machine, after <see cref="ConnectAsync()"/>.</summary>
    public MelodyDevice? Device { get; private set; }

    public ToolOptions Options => options;

    /// <summary>Gets what reads a line that the terminal does not show. It writes the question with the action that it gets.</summary>
    public Func<Action, string?> ReadSecret { get; init; } = HiddenLine.Read;

    public CancellationToken CancellationToken => cancellationToken;

    public async Task<MelodyDevice> ConnectAsync() => Device = await MelodyDevice.ConnectAsync(options.Device, CreateOptions(), cancellationToken);

    /// <summary>Gets a machine without a connection, for what QEMU does.</summary>
    /// <param name="name">Its name, or <see langword="null"/> for the one of the options.</param>
    public MelodyDevice Choose(string? name = null) => Device = MelodyDevice.Create(name ?? options.Device, CreateOptions());

    /// <summary>Writes a result of the command: the data, or the text that is made from it.</summary>
    public void Write<T>(T value, JsonTypeInfo<T> type, Func<T, string> getText) => WriteRaw((options.IsJson ? JsonSerializer.Serialize(value, type) : getText(value).TrimEnd()) + Environment.NewLine);

    /// <summary>Writes a text that already has its line breaks.</summary>
    public void WriteRaw(string text)
    {
        lock (_gate)
        {
            output.Write(text);
            output.Flush();
        }
    }

    /// <summary>Tells a person what happens meanwhile. It is not part of the result.</summary>
    public void Tell(string text)
    {
        if (options.IsJson) return;
        lock (_gate) error.WriteLine(text);
    }

    /// <summary>Gets whether a person can answer a question.</summary>
    public bool CanAsk => answers is not null && !options.IsJson;

    /// <summary>Asks a person, who has to say yes.</summary>
    /// <param name="question">The question, without the possible answers.</param>
    public Task<bool> AskAsync(string question) => AskAsync(question, cancellationToken);

    /// <summary>Asks a person as long as the answer counts.</summary>
    /// <param name="question">The question, without the possible answers.</param>
    /// <param name="ended">Ends the wait for the answer. The end of the command has to end it too.</param>
    public async Task<bool> AskAsync(string question, CancellationToken ended)
    {
        Tell($"{question} [y/N]");
        return (await ReadAnswerAsync(ended))?.Trim().ToLowerInvariant() is "y" or "yes";
    }

    /// <summary>Asks a person for a text.</summary>
    /// <param name="question">The question. The person writes behind it.</param>
    /// <returns>The line exactly as it was written, or <see langword="null"/> at the end of the input.</returns>
    public async Task<string?> AskForTextAsync(string question)
    {
        lock (_gate) error.Write($"{question} ");
        return await ReadAnswerAsync(cancellationToken);
    }

    /// <summary>Asks a person for a password, which the terminal does not show.</summary>
    /// <param name="question">The question. The person writes behind it.</param>
    /// <returns>The line exactly as it was written, or <see langword="null"/> at the end of the input.</returns>
    public async Task<string?> AskForSecretAsync(string question)
    {
        try
        {
            return await Task.Run(() => ReadSecret(Ask), cancellationToken).WaitAsync(cancellationToken);
        }
        finally
        {
            // The terminal has not shown the Enter key either.
            lock (_gate) error.WriteLine();
        }

        void Ask()
        {
            lock (_gate) error.Write($"{question} ");
        }
    }

    /// <summary>Reads a line. A console does not end its wait for one when the command ends.</summary>
    private Task<string?> ReadAnswerAsync(CancellationToken ended) => Task.Run(answers!.ReadLine, ended).WaitAsync(ended);

    /// <summary>Writes what has failed: the data, or a text for a person.</summary>
    public void WriteError(ToolError failure) => error.WriteLine(options.IsJson ? JsonSerializer.Serialize(failure, ToolJson.Lines.ToolError) : ToolText.Clean($"{failure.Error}\n{failure.NextStep}"));

    public ValueTask DisposeAsync() => Device?.DisposeAsync() ?? ValueTask.CompletedTask;

    private MelodyDeviceOptions CreateOptions() => new() { IgnoresClaims = options.IsForced };
}
