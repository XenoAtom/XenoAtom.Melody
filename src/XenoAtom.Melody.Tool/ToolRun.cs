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
internal sealed class ToolRun(TextWriter output, TextWriter error, ToolOptions options, CancellationToken cancellationToken) : IAsyncDisposable
{
    private readonly Lock _gate = new();

    /// <summary>Gets the machine, after <see cref="ConnectAsync()"/>.</summary>
    public MelodyDevice? Device { get; private set; }

    public ToolOptions Options => options;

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

    /// <summary>Writes what has failed: the data, or a text for a person.</summary>
    public void WriteError(ToolError failure) => error.WriteLine(options.IsJson ? JsonSerializer.Serialize(failure, ToolJson.Lines.ToolError) : ToolText.Clean($"{failure.Error}\n{failure.NextStep}"));

    public ValueTask DisposeAsync() => Device?.DisposeAsync() ?? ValueTask.CompletedTask;

    private MelodyDeviceOptions CreateOptions() => new() { IgnoresClaims = options.IsForced };
}
