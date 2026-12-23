// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;

namespace XenoAtom.Melody.Services.Control;

/// <summary>What the process of each service offers to System, over the descriptor <see cref="MelodyHost.ControlFd"/>.</summary>
[MelodyContract("melody.process", 1, Json = typeof(ControlJson), MaxAttachments = 16)]
public interface IMelodyProcess
{
    /// <summary>Creates and starts the service. It is ready with the answer. When it cannot start, the error is <see cref="ServiceErrorCodes.StartFailed"/> with the reason, and the process ends.</summary>
    /// <param name="info">What the service gets.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    /// <remarks>System has the time limit, because a service that a person debugs has none.</remarks>
    [Deadline(24 * 60 * 60)]
    Task StartAsync(StartInfo info, CancellationToken cancellationToken);

    /// <summary>Gives the service the connection of a client, whose first calls can already be in it. Only after the start.</summary>
    /// <param name="contract">The contract that the client calls.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="caller">Who the client is.</param>
    /// <param name="connection">A <c>SOCK_SEQPACKET</c> socket.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken);

    /// <summary>Answers as soon as the thread of the service is free. No answer means that it hangs.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends with the answer.</returns>
    [Deadline(15)]
    Task PingAsync(CancellationToken cancellationToken);

    /// <summary>Tells whether a debugger is attached. System asks it after a debugger has ended, because .NET does not notice that: a process whose debugger has not let go of it soon stands still.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>Whether .NET still thinks that a debugger is attached.</returns>
    [Deadline(15)]
    Task<bool> IsDebuggerAttachedAsync(CancellationToken cancellationToken);

    /// <summary>Changes which messages the service logs.</summary>
    /// <param name="logger">The name of a logger, or an empty text for all of them.</param>
    /// <param name="level">The lowest level that is logged, such as <c>debug</c>.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken);

    /// <summary>Stops the service. The process ends after the answer.</summary>
    /// <param name="cancellationToken">Cancels what the service still does.</param>
    /// <returns>A task that ends when the service has stopped.</returns>
    Task StopAsync(CancellationToken cancellationToken);
}
