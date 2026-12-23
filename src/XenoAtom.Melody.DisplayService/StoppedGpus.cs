// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DisplayService;

/// <summary>
/// The starts of the GPU that the display has given up, because they still wait for the image of an app. This can take as long as the app wants, so one app can only have one of them: until it has ended, the GPU
/// draws nothing else for this app.
/// </summary>
internal sealed class StoppedGpus
{
    private const int Limit = 3;

    private readonly List<(uint User, Func<bool> HasEnded)> _all = [];

    /// <summary>Gets whether there are so many that the GPU must not be started once more. Each one has the memory of a driver.</summary>
    internal bool IsFull
    {
        get
        {
            Forget();
            return _all.Count >= Limit;
        }
    }

    /// <summary>Adds one.</summary>
    /// <param name="user">The user of the app.</param>
    /// <param name="hasEnded">Says whether it has given back everything.</param>
    internal void Add(uint user, Func<bool> hasEnded) => _all.Add((user, hasEnded));

    /// <summary>Gets whether one of them still waits for an app.</summary>
    /// <param name="user">The user of the app.</param>
    internal bool WaitsFor(uint user)
    {
        Forget();
        return _all.Exists(gpu => gpu.User == user);
    }

    private void Forget() => _all.RemoveAll(static gpu => gpu.HasEnded());
}
