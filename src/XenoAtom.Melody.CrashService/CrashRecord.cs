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
internal sealed record CrashRecord(DateTimeOffset Time, Guid Boot, string Component, int ProcessId, string Signal, CrashParts Parts, string? Exception = null, string? Method = null)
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

    /// <summary>Tells whether both together are a whole report.</summary>
    internal bool IsOtherPartOf(CrashRecord other) =>
        (Parts ^ other.Parts) == (CrashParts.Runtime | CrashParts.Dump) && IsOfSameCrash(other);

    /// <summary>Tells whether both are of the same crash.</summary>
    internal bool IsOfSameCrash(CrashRecord other) =>
        Boot == other.Boot && Boot != Guid.Empty && ProcessId == other.ProcessId &&
        (Component == other.Component || Component == CrashReport.UnknownComponent || other.Component == CrashReport.UnknownComponent) &&
        (Time - other.Time).Duration() <= MaxTimeBetweenParts;

    /// <summary>Puts the two parts of a crash together: the C# stacks, then what the kernel says.</summary>
    internal static (CrashRecord Record, string Text) Join(CrashRecord record, string text, CrashRecord other, string otherText)
    {
        (CrashRecord runtime, string runtimeText, CrashRecord dump, string dumpText) = record.Parts == CrashParts.Runtime ? (record, text, other, otherText) : (other, otherText, record, text);
        return (dump with
        {
            Component = dump.Component == CrashReport.UnknownComponent ? runtime.Component : dump.Component,
            Signal = dump.Signal == RuntimeReport.UnknownSignal ? runtime.Signal : dump.Signal,
            Parts = CrashParts.Runtime | CrashParts.Dump,
            Exception = runtime.Exception,
            Method = runtime.Method,
        }, $"{runtimeText}\n{dumpText}");
    }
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
