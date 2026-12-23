// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

// The diagnostics of .NET in a service, for the profilers on this PC.
public sealed partial class MelodyDevice
{
    /// <summary>Tells whether a profiler can connect with a service now.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> when it runs without diagnostics, as every service of the image does. <see cref="EnsureDiagnosticsAsync"/> starts it with them.</returns>
    /// <exception cref="JsonRpcException">There is no such service, it does not run, or the machine does not answer.</exception>
    public async Task<bool> HasDiagnosticsAsync(string service, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        try
        {
            await using Stream tunnel = await OpenDiagnosticTunnelAsync(service, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (JsonRpcException exception) when (exception.Code == DeployErrorCodes.NoDiagnostics)
        {
            return false;
        }
    }

    /// <summary>Makes sure that a profiler can connect with a service. One of the image has to start again for it, and keeps its diagnostics until its next start.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="canRestart">Whether the service may start again. Its callers wait meanwhile, and it loses its state.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>Whether the service has started again.</returns>
    /// <exception cref="JsonRpcException">There is no such service, it does not run, a deployment runs, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">The service has to start again and may not, or it does not start, or somebody else has claimed the machine.</exception>
    public async Task<bool> EnsureDiagnosticsAsync(string service, bool canRestart, CancellationToken cancellationToken = default)
    {
        if (await HasDiagnosticsAsync(service, cancellationToken).ConfigureAwait(false)) return false;
        if (!canRestart) throw CreateNoDiagnosticsError(service);
        ServiceChange change = await ChangeAsync(service, Open<IDeploy>().RestartForDiagnosticsAsync, cancellationToken, DeployErrorCodes.StartFailed).ConfigureAwait(false);
        if (change.Error is { } error) throw new MelodyDeviceException($"{service} was not started with diagnostics: {error}", $"'melody services why {service}' tells more.");
        return true;
    }

    /// <summary>Opens the diagnostic port of a service on this PC, for each tool of .NET that knows <c>--diagnostic-port</c>. Only the user of this PC can connect with it.</summary>
    /// <param name="service">The id of the service. It needs diagnostics: see <see cref="EnsureDiagnosticsAsync"/>.</param>
    /// <param name="onError">Gets why a tool got no connection with the service. Any thread can call it.</param>
    /// <returns>The port, with an address of its own. The caller disposes it, before this object.</returns>
    /// <exception cref="MelodyDeviceException">Another program has taken the address of the port.</exception>
    public DiagnosticPort OpenDiagnosticPort(string service, Action<MelodyDeviceException>? onError = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);

        // All users of a Windows PC share the names of pipes. One that nobody can guess is still free.
        return new DiagnosticPort($"{Name}.{service}.{RandomNumberGenerator.GetHexString(8, lowercase: true)}", async cancellationToken =>
        {
            try
            {
                return await OpenDiagnosticTunnelAsync(service, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException exception)
            {
                // The service can have started again since the port was opened.
                onError?.Invoke(exception.Code == DeployErrorCodes.NoDiagnostics ? CreateNoDiagnosticsError(service) : Explain(exception));
                return null;
            }
        });
    }

    private static MelodyDeviceException CreateNoDiagnosticsError(string service) => new($"{service} runs without diagnostics, as every service of the image does.",
        "To start it again with them, do it again with '--restart'. Its callers wait meanwhile, and it loses what it only has in memory.");

    /// <summary>Opens a tunnel. System does not wait for the service here, so only a machine that does not answer needs longer than a call.</summary>
    private async Task<Stream> OpenDiagnosticTunnelAsync(string service, CancellationToken cancellationToken)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(_options.Deadline);
        try
        {
            return await OpenTunnelAsync(new TunnelRequest(TunnelKind.Diagnostics, service), time.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.DeadlineExceeded, $"{Name} has not opened the diagnostics of {service} in {_options.Deadline.TotalSeconds:0} seconds.", exception);
        }
    }
}
