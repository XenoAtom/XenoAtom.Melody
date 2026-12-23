// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService;

/// <summary>
/// The reports in the state directory. Each one is a file of a <see cref="CrashReportStore"/>, which keeps the latest ones: a line with the <see cref="CrashRecord"/>, then the text for a person.
/// </summary>
/// <remarks>
/// Any thread can use it. The methods wait for the disk, except <see cref="HasOtherPart"/> and the properties. A report that cannot be written stays in memory until it can, or until the process ends.
/// </remarks>
internal sealed class CrashStore(string directory)
{
    /// <summary>The most reports that wait in memory for the disk.</summary>
    internal const int MaxUnsaved = 16;

    private static readonly Logger Log = LogManager.GetLogger("crash");

    private readonly CrashReportStore _files = new(directory);
    private readonly Lock _gate = new();
    private bool _isLoaded;
    private int _lastUnsaved;

    // The latest one first. It is replaced as a whole under the lock, so that everybody can read it without waiting for the disk.
    private volatile Entry[] _entries = [];

    /// <summary>A crash.</summary>
    /// <param name="Id">The name of the file without its extension, or a name of its own as long as there is none.</param>
    /// <param name="Record">What the service knows of it.</param>
    /// <param name="Unsaved">The text, if it is not on the disk.</param>
    /// <param name="HasFile">Whether there is a file, which can be older than <paramref name="Unsaved"/>.</param>
    private sealed record Entry(string Id, CrashRecord Record, string? Unsaved, bool HasFile);

    /// <summary>Gets the crashes, the latest one first.</summary>
    internal Watched<CrashInfo[]> Crashes { get; } = new([]);

    /// <summary>Gets whether a report waits for the disk.</summary>
    internal bool HasUnsaved => Array.Exists(_entries, static entry => entry.Unsaved is not null);

    /// <summary>Tells whether the store has the other part of a crash.</summary>
    internal bool HasOtherPart(CrashRecord part) => Array.Exists(_entries, entry => part.IsOtherPartOf(entry.Record));

    /// <summary>Reads what is on the disk, and writes what waits for it.</summary>
    /// <exception cref="IOException">The disk does not work. The other storage errors of <see cref="CrashReportStore.IsStorageError"/> are possible too.</exception>
    internal void Synchronize()
    {
        lock (_gate)
        {
            Load();
            // The oldest one first, because the number of a file gives its place after a restart.
            foreach (Entry entry in _entries.Reverse())
            {
                if (entry.Unsaved is null) continue;
                string id = Write(entry.HasFile ? entry.Id : null, entry.Record, entry.Unsaved);
                Replace(entry, new Entry(id, entry.Record, Unsaved: null, HasFile: true));
            }

            RemoveDeleted();
        }
    }

    /// <inheritdoc cref="Add(CrashRecord, string, bool, Func{bool}?, out bool)"/>
    internal CrashInfo? Add(CrashRecord record, string text, bool keepUnsaved, Func<bool>? allow = null) => Add(record, text, keepUnsaved, allow, out _);

    /// <summary>Adds a crash, or a part to the crash that has the other one. A part that the store has is not added again.</summary>
    /// <param name="record">What is known of it.</param>
    /// <param name="text">The report.</param>
    /// <param name="keepUnsaved">Whether it stays in memory when it cannot be written, because nobody can give it again.</param>
    /// <param name="allow">Decides whether to add a new crash, or <see langword="null"/> when that is already decided.</param>
    /// <param name="isKnown">Whether nothing was added, because the store has it.</param>
    /// <returns>The crash, or <see langword="null"/> if it was not allowed.</returns>
    /// <exception cref="IOException">It could not be written and is not kept. The other storage errors of <see cref="CrashReportStore.IsStorageError"/> are possible too.</exception>
    internal CrashInfo? Add(CrashRecord record, string text, bool keepUnsaved, Func<bool>? allow, out bool isKnown)
    {
        lock (_gate)
        {
            isKnown = false;
            Exception? failure = null;
            try
            {
                Synchronize();
            }
            catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
            {
                failure = exception;
            }

            if (Array.Find(_entries, entry => entry.Record.Includes(record)) is { } known)
            {
                isKnown = true;
                return known.Record.ToInfo(known.Id);
            }

            // With a process id that was used again, more than one can match. .NET writes its report just before the dump.
            Entry? other = _entries.Where(entry => record.IsOtherPartOf(entry.Record)).MinBy(entry => (entry.Record.Time - record.Time).Duration());
            if (other is not null && TryReadText(other) is { } otherText) (record, text) = CrashRecord.Join(record, text, other.Record, otherText);
            else if (allow is not null && !allow()) return null;
            else other = null;

            Entry? added = null;
            if (failure is null)
            {
                try
                {
                    added = new Entry(Write(other is { HasFile: true } ? other.Id : null, record, text), record, Unsaved: null, HasFile: true);
                }
                catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
                {
                    failure = exception;
                }
            }

            if (added is null)
            {
                if (!keepUnsaved) throw new IOException($"The report cannot be written: {failure!.Message}", failure);
                Log.Error($"A crash report cannot be written, and stays in memory: {failure!.Message}");
                added = new Entry(other?.Id ?? $"unsaved-{++_lastUnsaved}", record, text, other is { HasFile: true });
            }

            Replace(other, added);
            if (failure is null) RemoveDeleted();
            else LimitUnsaved();
            return record.ToInfo(added.Id);
        }
    }

    /// <summary>Adds a crash of the kernel, unless the store has it. The kernel gives it at each boot until one is confirmed.</summary>
    /// <returns>Whether it is new, and whether it is on the disk.</returns>
    internal (bool IsNew, bool IsSaved) AddKernelCrash(KernelCrash crash)
    {
        lock (_gate)
        {
            var record = new CrashRecord(crash.Time, Guid.Empty, KernelCrashLog.Component, 0, crash.IsPanic ? "panic" : "oops", CrashParts.KernelLog);
            string text = crash.Format();
            try
            {
                Synchronize();
            }
            catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
            {
                // It is tried again below, where the message is written.
            }

            if (Array.Find(_entries, entry => entry.Record == record && TryReadText(entry) == text) is { } known) return (false, known.Unsaved is null);
            string id = Add(record, text, keepUnsaved: true)!.Id;
            return (true, Array.Exists(_entries, entry => entry.Id == id && entry.Unsaved is null));
        }
    }

    /// <summary>Reads a report.</summary>
    /// <param name="id">The name that a client gives. It is only compared, and never becomes a path.</param>
    /// <returns>The text, or <see langword="null"/> if there is no such report.</returns>
    internal string? ReadReport(string id) => Array.Find(_entries, entry => entry.Id == id) is { } entry ? TryReadText(entry) : null;

    private void Load()
    {
        if (_isLoaded) return;
        var entries = new List<Entry>(_entries);
        foreach (string path in _files.ListReports())
        {
            try
            {
                using StreamReader reader = Open(path);
                if (reader.ReadLine() is { } line && JsonSerializer.Deserialize(line, CrashRecordJson.Default.CrashRecord) is { } record)
                    entries.Add(new Entry(Path.GetFileNameWithoutExtension(path), record, Unsaved: null, HasFile: true));
            }
            catch (Exception exception) when (CrashReportStore.IsStorageError(exception) || exception is JsonException)
            {
                Log.Warn($"The crash report '{Path.GetFileName(path)}' cannot be read: {exception.Message}");
            }
        }

        _isLoaded = true;
        Publish(entries);
    }

    /// <summary>Writes a report durably.</summary>
    /// <param name="id">The file to replace, or <see langword="null"/> for a new one.</param>
    /// <returns>The name of the file.</returns>
    private string Write(string? id, CrashRecord record, string text)
    {
        // It also removes what an interrupted write has left.
        string next = _files.Prepare(record.Component, record.ProcessId);
        _files.Write(id ?? next, $"{JsonSerializer.Serialize(record, CrashRecordJson.Default.CrashRecord)}\n{text}", replace: id is not null);
        return id ?? next;
    }

    private string? TryReadText(Entry entry)
    {
        if (entry.Unsaved is not null) return entry.Unsaved;
        try
        {
            using StreamReader reader = Open(Path.Combine(directory, entry.Id + ".txt"));
            reader.ReadLine();
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (CrashReportStore.IsStorageError(exception))
        {
            // A newer report can have replaced it a moment ago.
            if (exception is not FileNotFoundException) Log.Warn($"The crash report '{entry.Id}' cannot be read: {exception.Message}");
            return null;
        }
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);

    /// <summary>Puts a crash in the place of an older state of it, or before all others.</summary>
    private void Replace(Entry? previous, Entry entry)
    {
        var entries = new List<Entry>(_entries);
        int index = previous is null ? -1 : entries.IndexOf(previous);
        if (index < 0) entries.Insert(0, entry);
        else entries[index] = entry;
        Publish(entries);
    }

    /// <summary>Forgets the reports whose files the limits have removed.</summary>
    private void RemoveDeleted()
    {
        HashSet<string> names = [.. _files.ListReports().Select(static path => Path.GetFileNameWithoutExtension(path)!)];
        if (Array.Exists(_entries, IsDeleted)) Publish([.. _entries.Where(entry => !IsDeleted(entry))]);

        bool IsDeleted(Entry entry) => entry.Unsaved is null && !names.Contains(entry.Id);
    }

    private void LimitUnsaved()
    {
        if (_entries.Count(static entry => entry.Unsaved is not null) <= MaxUnsaved) return;
        Entry oldest = _entries.Last(static entry => entry.Unsaved is not null);
        Log.Error($"The crash report '{oldest.Id}' of '{oldest.Record.Component}' is lost, because too many wait for the disk.");
        Publish([.. _entries.Where(entry => entry != oldest)]);
    }

    private void Publish(List<Entry> entries)
    {
        _entries = [.. entries];
        Crashes.Value = [.. entries.Take(CrashReportStore.MaxReports).Select(static entry => entry.Record.ToInfo(entry.Id))];
    }
}
