// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Asks for a program of the image that the service starts, for example <c>mke2fs</c>. The image must have it in <c>/sbin</c>, and the service finds it there too. Start it with
/// <see cref="System.Diagnostics.Process"/>: it runs in the sandbox of the service, with the same rights and as a part of its limits.
/// </summary>
/// <param name="name">The name of the program, without a path.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class UseProgramAttribute(string name) : Attribute
{
    /// <summary>Gets the name of the program.</summary>
    public string Name { get; } = name;
}
