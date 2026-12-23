// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService;

/// <summary>What the service knows of a crash without its report. It is the first line of the file, in JSON.</summary>
/// <param name="Time">See <see cref="CrashInfo.Time"/>.</param>
/// <param name="Boot">See <see cref="CrashInfo.Boot"/>. It is empty when nobody knows the boot, as for a crash of the kernel.</param>
/// <param name="Component">See <see cref="CrashInfo.Component"/>.</param>
/// <param name="ProcessId">See <see cref="CrashInfo.ProcessId"/>.</param>
/// <param name="Signal">See <see cref="CrashInfo.Signal"/>.</param>
/// <param name="Parts">What the report consists of.</param>
/// <param name="Exception">See <see cref="CrashInfo.Exception"/>, but whole.</param>
/// <param name="Method">See <see cref="CrashInfo.Method"/>, but whole.</param>
/// <param name="RuntimeTime">The time of the report of .NET, when <paramref name="Time"/> is the one of the dump.</param>
internal sealed record CrashRecord(DateTimeOffset Time, Guid Boot, string Component, int ProcessId, string Signal, CrashParts Parts, string? Exception = null, string? Method = null, DateTimeOffset? RuntimeTime = null)
{
    /// <summary>The most bytes of <see cref="Exception"/> and of <see cref="Method"/> in a <see cref="CrashInfo"/>, so that 50 of them fit into one message.</summary>
    internal const int MaxTextBytes = 380;

    /// <summary>
    /// The most time between the two parts of a crash. .NET writes its report just before the dump, but System can give it to the service later, so it is the time of the file that counts.
    /// The kernel gives the number of a process again only after many thousands of others.
    /// </summary>
    internal static readonly TimeSpan MaxTimeBetweenParts = TimeSpan.FromMinutes(5);

    internal CrashInfo ToInfo(string id) =>
        new(id, Time, Boot, Component, ProcessId, Signal, Exception is null ? null : JsonTextLimit.Cut(Exception, MaxTextBytes), Method is null ? null : JsonTextLimit.Cut(Method, MaxTextBytes));

    /// <summary>Tells whether this belongs into the report of the other one: both together are a whole report, or the other one is only a signal.</summary>
    internal bool IsOtherPartOf(CrashRecord other) =>
        ((Parts ^ other.Parts) == (CrashParts.Runtime | CrashParts.Dump) || (Parts != CrashParts.Exit && other.Parts == CrashParts.Exit)) && IsOfSameCrash(other);

    /// <summary>
    /// Tells whether this crash already has a part. System gives a file again when it got no answer, also after a restart of the machine: nobody knows the boot of the file then, but its time is the same.
    /// </summary>
    internal bool Includes(CrashRecord part) => part.Parts switch
    {
        CrashParts.Exit => IsOfSameCrash(part),
        CrashParts.Dump => Parts.HasFlag(CrashParts.Dump) && IsOfSameProcess(part) && Time == part.Time,
        CrashParts.Runtime => Parts.HasFlag(CrashParts.Runtime) && IsOfSameProcess(part) && (RuntimeTime ?? Time) == part.Time,
        _ => false,
    };

    private bool IsOfSameCrash(CrashRecord other) =>
        Boot == other.Boot && Boot != Guid.Empty && IsOfSameProcess(other) && (Time - other.Time).Duration() <= MaxTimeBetweenParts;

    private bool IsOfSameProcess(CrashRecord other) =>
        ProcessId == other.ProcessId && (Component == other.Component || Component == CrashReport.UnknownComponent || other.Component == CrashReport.UnknownComponent);

    /// <summary>Puts the two parts of a crash together: the C# stacks, then what the kernel says. Of one that is only a signal, no text stays.</summary>
    internal static (CrashRecord Record, string Text) Join(CrashRecord record, string text, CrashRecord other, string otherText)
    {
        if (other.Parts == CrashParts.Exit) return (record.CompleteWith(other), text);
        (CrashRecord runtime, string runtimeText, CrashRecord dump, string dumpText) = record.Parts == CrashParts.Runtime ? (record, text, other, otherText) : (other, otherText, record, text);
        return (dump.CompleteWith(runtime) with
        {
            Parts = CrashParts.Runtime | CrashParts.Dump,
            Exception = runtime.Exception,
            Method = runtime.Method,
            RuntimeTime = runtime.Time,
        }, $"{runtimeText}\n{dumpText}");
    }

    private CrashRecord CompleteWith(CrashRecord other) => this with
    {
        Component = Component == CrashReport.UnknownComponent ? other.Component : Component,
        Signal = Signal == RuntimeReport.UnknownSignal ? other.Signal : Signal,
    };
}

/// <summary>The parts of a report.</summary>
[Flags]
internal enum CrashParts
{
    /// <summary>What .NET wrote.</summary>
    Runtime = 1,

    /// <summary>What the core dump tells.</summary>
    Dump = 2,

    /// <summary>The log of a crash of the kernel.</summary>
    KernelLog = 4,

    /// <summary>Only the signal, because the process has left nothing.</summary>
    Exit = 8,
}

/// <summary>The first line of a file.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CrashRecord))]
internal sealed partial class CrashRecordJson : JsonSerializerContext;
