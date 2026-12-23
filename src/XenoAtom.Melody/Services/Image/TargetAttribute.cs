// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Adds services to a target of an image. The machine starts one target, for example <c>desktop</c>. Several attributes with the same name, also in an image that extends
/// another one, add to the same target.
/// </summary>
/// <param name="name">The name of the target, such as <c>desktop</c>.</param>
/// <param name="services">The ids of the services. Those with <see cref="ServiceStart.Boot"/> start with the target. The others start when somebody calls them.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class TargetAttribute(string name, params string[] services) : Attribute
{
    /// <summary>Gets the name of the target.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the ids of the services.</summary>
    public string[] Services { get; } = services;

    /// <summary>Gets or sets other targets, whose services belong to this one too.</summary>
    public string[] Includes { get; set; } = [];

    /// <summary>Gets or sets those services of the target without which the system is not usable. They always start with the target. When one of them fails, the generation is bad.</summary>
    public string[] Required { get; set; } = [];

    /// <summary>Gets or sets whether the machine starts this target when the kernel command line has no <c>melody.target</c>. The last one counts, so an image can change the one that it extends.</summary>
    public bool IsDefault { get; set; }
}
