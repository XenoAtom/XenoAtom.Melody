// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What a change of a group of settings can break. It decides what must happen before System saves the change.</summary>
public enum SettingRisk
{
    /// <summary>Nothing outside of the service. The change is saved when the service works with it.</summary>
    None,

    /// <summary>The machine may no longer be reachable over the network.</summary>
    LosesConnection,

    /// <summary>The screen may stay dark. Only a person in front of it can say that it works.</summary>
    LosesScreen,

    /// <summary>Somebody may get more access to the machine than before. A person has to allow it.</summary>
    WeakensSecurity,
}
