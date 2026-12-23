// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Tells what a program of an image is.</summary>
public enum ServiceKind
{
    /// <summary>It offers contracts, and runs until System stops it.</summary>
    Service = 0,

    /// <summary>It only uses contracts, and may end by itself.</summary>
    App = 1,
}
