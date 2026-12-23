// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Asks for one privilege of the kernel.</summary>
/// <param name="right">The privilege.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class UseKernelRightAttribute(KernelRight right) : Attribute
{
    /// <summary>Gets the privilege.</summary>
    public KernelRight Right { get; } = right;
}
