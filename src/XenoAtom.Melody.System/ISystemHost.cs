// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.SystemHost;

/// <summary>What Stage 2 does beside the services, until something ends it.</summary>
internal interface ISystemHost
{
    /// <summary>Gets why it ends.</summary>
    SystemEnd End { get; }

    /// <summary>Gets the generation that it starts with <see cref="SystemEnd.Restart"/>, or <see langword="null"/> when it does not ask for one.</summary>
    string? NextGeneration => null;

    /// <summary>Gets a token that is canceled when it was asked to end.</summary>
    CancellationToken ShutdownToken { get; }

    /// <summary>Asks it to end. Only the first request counts. From any thread.</summary>
    /// <param name="end">Why it ends.</param>
    void RequestShutdown(SystemEnd end = SystemEnd.Stop);

    /// <summary>Works until it was asked to end.</summary>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>Why it has ended.</returns>
    Task<SystemEnd> RunAsync(CancellationToken cancellationToken = default);
}
