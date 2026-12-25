// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Control;

/// <summary>What the process of each service offers to System, over the descriptor <see cref="MelodyHost.ControlFd"/>.</summary>
[MelodyContract("melody.process", 1, Json = typeof(ControlJson), MaxAttachments = 16)]
public interface IMelodyProcess
{
    /// <summary>Creates and starts the service. It is ready with the answer. When it cannot start, the error is <see cref="ServiceErrorCodes.StartFailed"/> with the reason, and the process ends.</summary>
    /// <param name="info">What the service gets.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    [Deadline(30)]
    Task StartAsync(StartInfo info, CancellationToken cancellationToken);

    /// <summary>Runs <see cref="ICheckSettings.Check"/> for a group of settings, before or after the start of the service.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="values">The values as a JSON object. System has checked them against the schema of the group.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>What is wrong with the values.</returns>
    [Deadline(5)]
    Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken);

    /// <summary>Converts the values of replaced settings, see <see cref="IReplaceSettings{T}"/>. It runs before <see cref="CheckSettingsAsync"/>, which gets the result. A service that was built before this method has no replaced settings.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="values">The old settings that one newer setting replaces, as a JSON object. System has checked them against the schema of the group.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The group with the newer setting, as a JSON object. System checks this setting, and ignores all others.</returns>
    [Deadline(5)]
    Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken);

    /// <summary>Gives a service that is ready other values of a live group, see <see cref="IUseSettings{T}"/>. The answer means that it uses them, so it belongs to this change and to this process. The process tries the values until <see cref="KeepSettingsAsync"/>.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="values">All values of the group that somebody has set, as a JSON object. For a password, there is only the mark that the group has one. It is the one that the process already has.</param>
    /// <param name="cancellationToken">Is cancelled when System does not wait any longer.</param>
    /// <returns>Why the service cannot use them, or <see langword="null"/>.</returns>
    [Deadline(15)]
    Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken);

    /// <summary>Tells a process that tries settings (<see cref="StartInfo.IsTrial"/>, <see cref="UseSettingsAsync"/>) that they are saved now. It goes on with them.</summary>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task KeepSettingsAsync(CancellationToken cancellationToken);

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
