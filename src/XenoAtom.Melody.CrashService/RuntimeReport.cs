// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// The crash report that .NET writes when a process ends because of an exception or a signal: the C# stacks of its threads.
/// </summary>
/// <remarks>
/// The crashed process wrote it, and can write what it wants. So a file that is too large, too deep or damaged gives what could be read of it, and every text has a limit and stays on its line.
/// </remarks>
internal sealed class RuntimeReport
{
    /// <summary>The most bytes that are read of a file. .NET writes about 10 KiB.</summary>
    internal const int MaxBytes = 256 * 1024;

    /// <summary>The most characters of <see cref="Format"/>.</summary>
    internal const int MaxLength = 256 * 1024;

    /// <summary>.NET needs 6.</summary>
    internal const int MaxDepth = 16;

    /// <summary>What <see cref="Signal"/> is without a known signal.</summary>
    internal const string UnknownSignal = "unknown";

    private const string CoreLibrary = "System.Private.CoreLib";

    private readonly List<RuntimeThread> _threads = [];
    private string? _processName, _version, _architecture, _signal;

    private RuntimeReport()
    {
    }

    /// <summary>Gets the type of the exception, or <see langword="null"/>. .NET does not write its message.</summary>
    internal string? Exception { get; private set; }

    /// <summary>Gets the C# method that crashed, or <see langword="null"/>: the latest one that does not belong to the core library, which only throws for others.</summary>
    internal string? Method
    {
        get
        {
            if (_threads.Find(static thread => thread.IsCrashed) is not { } crashed) return null;
            return (crashed.Frames.Find(static frame => frame.Method is not null && frame.File != CoreLibrary) ?? crashed.Frames.Find(static frame => frame.Method is not null))?.Method;
        }
    }

    /// <summary>Gets the name of the signal that ended the process.</summary>
    internal string Signal =>
        !int.TryParse(_signal, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is 0 or > 64 ? UnknownSignal
        : CrashReport.GetSignalName(number) ?? string.Create(CultureInfo.InvariantCulture, $"signal {number}");

    /// <summary>Gets why a part is missing, or <see langword="null"/>.</summary>
    internal string? Incomplete { get; private set; }

    /// <summary>Reads as much as it can.</summary>
    /// <param name="json">The start of the file. One byte more than <see cref="MaxBytes"/> shows that it is too large.</param>
    internal static RuntimeReport Parse(ReadOnlySpan<byte> json)
    {
        var report = new RuntimeReport();
        if (json.IsEmpty)
        {
            report.Incomplete = "the file is empty";
            return report;
        }

        if (json.Length > MaxBytes)
        {
            json = json[..MaxBytes];
            report.Incomplete = $"the file is larger than {MaxBytes / 1024} KiB";
        }

        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaxDepth });
        try
        {
            report.Read(ref reader);
        }
        catch (JsonException)
        {
            report.Incomplete ??= string.Create(CultureInfo.InvariantCulture, $"the file is not JSON, or nested too deep, after byte {reader.BytesConsumed}");
        }

        return report;
    }

    /// <summary>Formats the report. The crashed thread comes first, and the end is cut at <see cref="MaxLength"/>.</summary>
    internal string Format(string component, int processId, DateTimeOffset time)
    {
        const string Cut = "  ... [cut]\n";
        var text = new StringBuilder(4096);
        text.Append(".NET crash report\n\n");
        Line("component", component);
        Line("process", string.Create(CultureInfo.InvariantCulture, $"{_processName ?? "?"}, pid {processId}"));
        if (_version is not null) Line("runtime", $"{_version} ({_architecture ?? "?"})");
        if (Exception is not null) Line("exception", Exception);
        if (Method is { } method) Line("method", method);
        Line("signal", Signal);
        Line("time", time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        if (Incomplete is not null) Line("incomplete", Incomplete);

        foreach (RuntimeThread thread in _threads.OrderByDescending(static thread => thread.IsCrashed))
        {
            text.Append("\nthread ").Append(FormatNumber(thread.Id)).Append(thread.IsCrashed ? " crashed" : string.Empty);
            if (thread.HResult is not null) text.Append(" (").Append(thread.HResult).Append(')');
            text.Append('\n');
            if (thread.Frames.Count == 0) text.Append("  no C# code\n");
            foreach (RuntimeFrame frame in thread.Frames)
            {
                text.Append("  at ").Append(frame.Method ?? frame.Address ?? "?");
                if (frame.File is not null) text.Append(" in ").Append(frame.File);
                if (frame.Offset is not null) text.Append(", IL offset ").Append(frame.Offset);
                text.Append('\n');
                if (text.Length > MaxLength) break;
            }

            if (text.Length > MaxLength - Cut.Length)
            {
                text.Length = MaxLength - Cut.Length;
                if (char.IsHighSurrogate(text[^1])) text.Length--;
                return text.Append(Cut).ToString();
            }
        }

        return text.ToString();

        void Line(string name, string value) => text.Append(CultureInfo.InvariantCulture, $"{name,-11} {CrashReport.Clean(value)}\n");
    }

    /// <summary>The dump has the ids of the threads as decimal numbers.</summary>
    private static string FormatNumber(string? id) =>
        id is not null && id.StartsWith("0x", StringComparison.Ordinal) && int.TryParse(id.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : id ?? "?";

    private void Read(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (!BeginObject(ref reader)) throw new JsonException();
        while (NextProperty(ref reader, out string? name))
        {
            if (name == "payload" && BeginObject(ref reader)) ReadPayload(ref reader);
            else if (name == "parameters" && BeginObject(ref reader))
            {
                while (NextProperty(ref reader, out name))
                {
                    if (name == "signal") _signal = ReadText(ref reader);
                    else reader.Skip();
                }
            }
            else reader.Skip();
        }
    }

    private void ReadPayload(ref Utf8JsonReader reader)
    {
        while (NextProperty(ref reader, out string? name))
        {
            if (name == "process_name") _processName = ReadText(ref reader);
            else if (name == "configuration" && BeginObject(ref reader))
            {
                while (NextProperty(ref reader, out name))
                {
                    if (name == "version") _version = ReadText(ref reader);
                    else if (name == "architecture") _architecture = ReadText(ref reader);
                    else reader.Skip();
                }
            }
            else if (name == "threads" && reader.TokenType == JsonTokenType.StartArray)
            {
                while (NextItem(ref reader))
                {
                    if (BeginObject(ref reader)) ReadThread(ref reader);
                }
            }
            else reader.Skip();
        }
    }

    private void ReadThread(ref Utf8JsonReader reader)
    {
        // What comes before damage in the file stays.
        var thread = new RuntimeThread();
        _threads.Add(thread);
        while (NextProperty(ref reader, out string? name))
        {
            switch (name)
            {
                case "native_thread_id": thread.Id = ReadText(ref reader); break;
                case "crashed": thread.IsCrashed = ReadText(ref reader) == "true"; break;
                case "managed_exception_type": Exception ??= ReadText(ref reader); break;
                case "managed_exception_hresult": thread.HResult = ReadText(ref reader); break;
                case "stack_frames" when reader.TokenType == JsonTokenType.StartArray:
                    while (NextItem(ref reader))
                    {
                        if (BeginObject(ref reader)) ReadFrame(ref reader, thread);
                    }
                    break;
                default: reader.Skip(); break;
            }
        }
    }

    private static void ReadFrame(ref Utf8JsonReader reader, RuntimeThread thread)
    {
        var frame = new RuntimeFrame();
        thread.Frames.Add(frame);
        while (NextProperty(ref reader, out string? name))
        {
            switch (name)
            {
                case "method_name": frame.Method = ReadText(ref reader); break;
                case "filename": frame.File = ReadText(ref reader); break;
                case "il_offset": frame.Offset = ReadText(ref reader); break;
                case "native_address": frame.Address = ReadText(ref reader); break;
                default: reader.Skip(); break;
            }
        }
    }

    /// <summary>Goes to the value of the next property, or to the end of the object.</summary>
    private static bool NextProperty(ref Utf8JsonReader reader, out string? name)
    {
        reader.Read();
        name = null;
        if (reader.TokenType == JsonTokenType.EndObject) return false;
        name = GetText(ref reader);
        reader.Read();
        return true;
    }

    private static bool NextItem(ref Utf8JsonReader reader)
    {
        reader.Read();
        return reader.TokenType != JsonTokenType.EndArray;
    }

    /// <summary>Skips a value that is not an object.</summary>
    private static bool BeginObject(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.StartObject) return true;
        reader.Skip();
        return false;
    }

    /// <summary>Reads a text without what could change its line. .NET writes all values as texts.</summary>
    private static string? ReadText(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string text = GetText(ref reader);
        return text.Length == 0 ? null : CrashReport.Clean(text);
    }

    private static string GetText(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName)
        {
            try
            {
                return reader.GetString()!;
            }
            catch (InvalidOperationException)
            {
                // It is not valid UTF-8, or has half a character.
            }
        }

        return Encoding.UTF8.GetString(reader.ValueSpan);
    }

    private sealed class RuntimeThread
    {
        internal string? Id, HResult;
        internal bool IsCrashed;
        internal List<RuntimeFrame> Frames { get; } = [];
    }

    private sealed class RuntimeFrame
    {
        internal string? Method, File, Offset, Address;
    }
}
