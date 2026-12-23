// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Contracts;

/// <summary>The crashes of all processes of the machine and of its kernel, also those of earlier boots.</summary>
[MelodyContract("melody.crash", 1, Json = typeof(CrashJson), MaxAttachments = 1)]
public interface ICrash
{
    /// <summary>Gets the crashes that have a report. Only the latest ones are kept.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The crashes, the latest one first.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive), Idempotent]
    Task<CrashInfo[]> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the report of a crash: a text for a person, with the C# stacks, the signal, the registers and the modules, as far as they are known. The call fails with
    /// <see cref="JsonRpcErrorCodes.NotFound"/> when there is no such report.
    /// </summary>
    /// <param name="id">The crash, from <see cref="CrashInfo.Id"/>.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The parts of the text, in their order. A part can end in the middle of a line.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<string> ReadReportAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Gives the crashes now, then each time a report is added, completed or removed. A slow reader misses some states, but never the last one.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The same as <see cref="ListAsync"/> each time.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive), Idempotent]
    IAsyncEnumerable<CrashInfo[]> WatchAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a file that a crashed process has left. Only System calls it, because the report believes what it says about the process. A report of .NET and a dump of the same process become one
    /// report, whichever comes first.
    /// </summary>
    /// <param name="kind">What the file is.</param>
    /// <param name="component">The id of the service, or <c>melody.system</c>.</param>
    /// <param name="processId">The process.</param>
    /// <param name="file">The file, open to read. Its content comes from the crashed process, so nobody trusts it.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the report is stored. The caller can then delete the file. It can give the same file again when it got no answer.</returns>
    [RequiresPermission("system", PermissionLevel.Restricted)]
    [Deadline(60)]
    Task AddFileAsync(CrashFile kind, string component, int processId, OwnedFd file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the crash of a process, unless there is a report of it: the process can have left no file, and nobody could receive its dump. This is how the service that offers this contract ends itself.
    /// Only System calls it, after it has added the files of the process. It has started the process, so the kernel tells it the signal.
    /// </summary>
    /// <param name="component">The id of the service.</param>
    /// <param name="processId">The process.</param>
    /// <param name="signal">The number of the signal that ended the process.</param>
    /// <param name="time">When it ended.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when there is a report.</returns>
    [RequiresPermission("system", PermissionLevel.Restricted)]
    [Deadline(60)]
    Task AddExitAsync(string component, int processId, int signal, DateTimeOffset time, CancellationToken cancellationToken = default);

    /// <summary>Tells that this boot works. The service then erases what the kernel has kept of its own crashes, which PID 1 counts as boots in a row that failed.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the records are erased. Their reports stay.</returns>
    [RequiresPermission("system", PermissionLevel.Restricted)]
    Task BootConfirmedAsync(CancellationToken cancellationToken = default);
}

/// <summary>What a file of a crashed process is.</summary>
public enum CrashFile
{
    /// <summary>The crash report that .NET writes, in JSON.</summary>
    RuntimeReport = 0,

    /// <summary>A core dump of the kernel.</summary>
    CoreDump = 1,
}

/// <summary>A crash.</summary>
/// <param name="Id">The name of the report, for <see cref="ICrash.ReadReportAsync"/>.</param>
/// <param name="Time">When it happened, by the clock of the machine at that time.</param>
/// <param name="Boot">The boot in which it happened, as the kernel names it.</param>
/// <param name="Component">Who crashed: the id of a service, <c>melody.system</c>, <c>kernel</c>, or <c>unknown</c>.</param>
/// <param name="ProcessId">The process, or 0 for the kernel.</param>
/// <param name="Signal">What ended the process, such as <c>SIGSEGV</c>, or <c>panic</c> for the kernel. Later versions can have more.</param>
/// <param name="Exception">The type of the .NET exception, or <see langword="null"/>. .NET does not write its message. A long one is cut here, but not in the report.</param>
/// <param name="Method">The C# method that crashed, or <see langword="null"/>. It is cut in the same way.</param>
public sealed record CrashInfo(string Id, DateTimeOffset Time, Guid Boot, string Component, int ProcessId, string Signal, string? Exception, string? Method);

/// <summary>The types of <see cref="ICrash"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(CrashInfo[]))]
[JsonSerializable(typeof(CrashFile))]
public sealed partial class CrashJson : JsonSerializerContext;
