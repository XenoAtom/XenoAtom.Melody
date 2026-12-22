// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Tells how much harm a permission can do, and so who must agree before a service gets it.</summary>
public enum PermissionLevel
{
    /// <summary>Harmless. A service that asks for it gets it.</summary>
    Normal = 0,

    /// <summary>Shows something private, such as the messages of other services. The person who installs the service must accept it.</summary>
    Sensitive = 1,

    /// <summary>Changes the machine, such as its clock. Only for a service from an owner that the machine trusts.</summary>
    Restricted = 2,

    /// <summary>For tools of developers. It does not exist outside of a development image.</summary>
    Development = 3,
}
