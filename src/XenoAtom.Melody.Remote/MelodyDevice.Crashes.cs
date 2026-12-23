// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>The report of a crash.</summary>
/// <param name="Crash">Who crashed, when and why.</param>
/// <param name="Text">The report for a person: the C# stacks, the signal, the registers and the modules, as far as they are known.</param>
public sealed record CrashReport(CrashInfo Crash, string Text);

public sealed partial class MelodyDevice
{
    /// <summary>What is read of a report at most. The machine cuts its reports long before.</summary>
    private const int MaxReportLength = 1024 * 1024;

    /// <summary>Reads the report of a crash.</summary>
    /// <param name="id">The crash, from <see cref="CrashInfo.Id"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The crash with its report.</returns>
    /// <exception cref="MelodyDeviceException">The machine has no such report.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task<CrashReport> ReadCrashReportAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ICrash crashes = Open<ICrash>();
        CrashInfo[] all = await crashes.ListAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Array.Find(all, crash => crash.Id == id) is { } crash)
            {
                var text = new StringBuilder();
                await foreach (string part in crashes.ReadReportAsync(id, cancellationToken).ConfigureAwait(false))
                {
                    text.Append(part, 0, Math.Min(part.Length, MaxReportLength - text.Length));
                    if (text.Length == MaxReportLength) break;
                }
                return new CrashReport(crash, text.ToString());
            }
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            // The machine has removed it meanwhile, because it only keeps the latest ones.
        }
        throw new MelodyDeviceException($"{Name} has no report of a crash '{id}'. It only keeps the latest ones.", $"'melody crashes --device {Name}' lists them.");
    }

    /// <summary>Finds the latest crash of a service, for an answer that is also useful without it.</summary>
    private async Task<CrashInfo?> TryFindCrashAsync(string service, CancellationToken cancellationToken)
    {
        try
        {
            return (await Open<ICrash>().ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(crash => crash.Component == service);
        }
        catch (JsonRpcException)
        {
            return null;
        }
    }
}
