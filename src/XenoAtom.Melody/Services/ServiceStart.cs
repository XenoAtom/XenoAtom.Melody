// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Tells when System starts a service.</summary>
public enum ServiceStart
{
    /// <summary>When a client calls it for the first time.</summary>
    Demand = 0,

    /// <summary>When the machine starts.</summary>
    Boot = 1,
}
