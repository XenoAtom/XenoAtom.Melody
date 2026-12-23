// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>A service that has something to do before its first call.</summary>
public interface IServiceStart
{
    /// <summary>
    /// Starts the service. It is ready when the task ends, and only then gets its first call. When the method fails, the start has failed and System tries it again later.
    /// </summary>
    /// <param name="cancellationToken">Cancelled when the service has to stop.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    /// <remarks>Do not wait here for another service: use <see cref="ServiceContext.RunInBackground"/>. The machine starts faster, and works when the other service does not.</remarks>
    Task StartAsync(CancellationToken cancellationToken);
}
