// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>A service that has something to do at its end, for example write what it holds in memory.</summary>
public interface IServiceStop
{
    /// <summary>
    /// Stops the service. Its clients are disconnected before, its calls and its work in the background are cancelled, and it gets no other call.
    /// </summary>
    /// <param name="cancellationToken">Cancelled when the time is over. System ends the process soon after.</param>
    /// <returns>A task that ends when the process can end.</returns>
    /// <remarks>It is not called when the service has crashed. So nothing important may depend on it.</remarks>
    Task StopAsync(CancellationToken cancellationToken);
}
