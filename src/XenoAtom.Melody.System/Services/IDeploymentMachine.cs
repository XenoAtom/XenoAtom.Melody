// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What a deployment needs of other parts of the machine. All members are called on the loop, and their exceptions become a part of the result of the deployment.</summary>
internal interface IDeploymentMachine
{
    /// <summary>Opens a file that the PC has sent, with <see cref="IDevlink.OpenFileAsync"/>.</summary>
    /// <param name="sha256">The hash of the file.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    Task<Stream> OpenFileAsync(string sha256, CancellationToken cancellationToken);

    /// <summary>Gets the messages of a component, with <see cref="ILog.QueryAsync"/>.</summary>
    /// <param name="component">The id of a service, or <see cref="Melody.Services.SystemContracts.Provider"/> for System.</param>
    /// <param name="since">The first moment, as <see cref="LogEntry.Uptime"/>.</param>
    /// <param name="cancellationToken">Cancels the call. It takes at most some seconds.</param>
    /// <returns>The messages since then in the order of their time, or only the latest ones.</returns>
    Task<LogEntry[]> GetMessagesAsync(string component, TimeSpan since, CancellationToken cancellationToken);

    /// <summary>Finds the report about a crash.</summary>
    /// <param name="component">The id of a service, or <see cref="Melody.Services.SystemContracts.Provider"/> for System.</param>
    /// <param name="since">The first moment, as the time since the start of the kernel.</param>
    /// <param name="cancellationToken">Cancels the call. It takes at most some seconds.</param>
    /// <returns>The id of the latest report since then, or <see langword="null"/>.</returns>
    Task<string?> FindCrashReportAsync(string component, TimeSpan since, CancellationToken cancellationToken);

    /// <summary>Asks PID 1 to start another generation in the place of this System. PID 1 goes back by itself when it does not start.</summary>
    /// <param name="generation">The id of the generation.</param>
    /// <returns>A task that ends when PID 1 has the message. This System ends soon after it.</returns>
    Task StartGenerationAsync(string generation);

    /// <summary>Writes the copy of the system that does not run, and orders its trial at the next start of the machine.</summary>
    /// <param name="disk">The disk with the new version.</param>
    /// <param name="extraArguments">Kernel parameters to add to those of the new version, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the update.</param>
    /// <returns>What was written.</returns>
    Task<DiskUpdate> UpdateFromDiskAsync(string disk, string? extraArguments, CancellationToken cancellationToken);

    /// <summary>Restarts the machine soon after this call.</summary>
    void Reboot();
}
