// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Renders the frames submitted by the demo application.
/// </summary>
public interface IDemoFrameSource : IDisposable
{
    /// <summary>Gets a short description of what renders the frames.</summary>
    string Description { get; }

    /// <summary>
    /// Renders the frame at <paramref name="time"/>.
    /// </summary>
    /// <param name="time">The time since the first frame.</param>
    /// <returns>Tightly packed RGBA8 pixels, valid until the next call.</returns>
    byte[] Render(TimeSpan time);
}
