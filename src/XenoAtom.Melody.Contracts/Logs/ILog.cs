// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Contracts;

/// <summary>The messages of all processes, of this boot and of earlier ones. To write one, a service uses <see cref="ServiceContext.Log"/>.</summary>
[MelodyContract("melody.log", 1, Json = typeof(LogJson), MaxAttachments = 1)]
public interface ILog
{
    /// <summary>Gives the boots that the log knows, the current one first.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The boots.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the latest messages that match, in the order of their time, with all that were written before the call. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the log does
    /// not know the boot.
    /// </summary>
    /// <param name="query">Which messages.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the same as <see cref="QueryAsync"/> for the current boot, then each new message that matches, at most about a second after it was written. New messages come in the order in which
    /// the log stores them. The stream fails with <see cref="JsonRpcErrorCodes.Exhausted"/> when the log has removed old messages, to make space, before a slow reader has asked for them.
    /// </summary>
    /// <param name="query">Which messages. <see cref="LogQuery.Boot"/> has to be 0.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages. The stream ends only with an error or a cancellation.</returns>
    [RequiresPermission("read", PermissionLevel.Sensitive)]
    IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the messages of a process. Only System calls it, because the log believes what it says about the process. The log removes a message from the socket only after it has stored it. So the
    /// caller keeps a copy of the socket until it is empty, and adds it again when the log has started again. Adding a socket twice to the same process of the log does nothing.
    /// </summary>
    /// <param name="source">The process.</param>
    /// <param name="socket">The end of a <c>SOCK_SEQPACKET</c> pair whose other end the process writes to.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the log reads from the socket.</returns>
    [RequiresPermission("add-source", PermissionLevel.Restricted)]
    Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken = default);
}

/// <summary>Which messages of the log to give.</summary>
/// <param name="Boot">0 for this boot, -1 for the one before.</param>
/// <param name="Level">The lowest level.</param>
/// <param name="Component">Only the messages of this service, or <see langword="null"/> for all.</param>
/// <param name="Count">How many messages at most, the latest ones: from 1 to 1000. More count as 1000.</param>
public sealed record LogQuery(int Boot = 0, LogLevel Level = LogLevel.Trace, string? Component = null, int Count = 200);

/// <summary>A message.</summary>
/// <param name="Id">A number that grows with each message that the log stores.</param>
/// <param name="Time">When the message was written.</param>
/// <param name="Uptime">The same as the time since the start of the kernel. It is right also when the clock was not.</param>
/// <param name="Level">The level.</param>
/// <param name="Component">Who wrote it: the id of a service, <c>melody.system</c>, <c>melody.init</c> or <c>kernel</c>.</param>
/// <param name="ProcessId">The process that wrote it.</param>
/// <param name="Logger">The name of the logger. It is empty for the kernel.</param>
/// <param name="EventId">The number of the event, or 0.</param>
/// <param name="Text">The text, as it was written: it can have line breaks and control characters. A very long one is cut, and its end says so.</param>
/// <param name="Exception">The exception, or <see langword="null"/>. It is cut in the same way.</param>
public sealed record LogEntry(long Id, DateTimeOffset Time, TimeSpan Uptime, LogLevel Level, string Component, int ProcessId, string Logger, int EventId, string Text, string? Exception);

/// <summary>A boot of the machine.</summary>
/// <param name="Boot">The number for <see cref="LogQuery.Boot"/>: 0 for this boot, -1 for the one before.</param>
/// <param name="Started">When it started, by the clock of the machine at that time.</param>
/// <param name="Ended">When it ended. <see langword="null"/> for this boot, and for one that did not end normally.</param>
/// <param name="Kernel">The release of the kernel.</param>
public sealed record LogBoot(int Boot, DateTimeOffset Started, DateTimeOffset? Ended, string Kernel);

/// <summary>The process behind the messages of one socket, as stated by System. The process itself never says who it is.</summary>
/// <param name="Component">The id of the service.</param>
/// <param name="Version">The version of the service, or the generation of System.</param>
/// <param name="Process">The name of the program.</param>
/// <param name="ProcessId">The process.</param>
public sealed record LogSource(string Component, string Version, string Process, int ProcessId);

/// <summary>The types of <see cref="ILog"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(LogBoot))]
[JsonSerializable(typeof(LogEntry))]
[JsonSerializable(typeof(LogQuery))]
[JsonSerializable(typeof(LogSource))]
public sealed partial class LogJson : JsonSerializerContext;
