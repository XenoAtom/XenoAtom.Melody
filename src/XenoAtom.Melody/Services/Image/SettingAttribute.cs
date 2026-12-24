// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Sets a value for a service of the image, instead of the default of the service. The machine itself can still have another one.</summary>
/// <param name="group">The name of the group of settings, such as <c>melody.time</c>. The service declares it with a record that has a <c>[MelodySettings]</c>.</param>
/// <param name="path">The setting in the group, such as <c>servers</c>, or a member of an entry, such as <c>cards/52:54:00:12:34:56/address</c>.</param>
/// <param name="text">The value as a text, such as <c>true</c> or <c>4.5</c>. A list has commas, and an empty text is an empty list. It goes into <c>boot-plan.json</c> in the image and must not be a secret.</param>
/// <remarks>When there are several ones for the same path, the last one counts. So an image can change the one that it extends.</remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SettingAttribute(string group, string path, string text) : Attribute
{
    /// <summary>Gets the name of the group.</summary>
    public string Group { get; } = group;

    /// <summary>Gets the path of the setting in the group.</summary>
    public string Path { get; } = path;

    /// <summary>Gets the value as a text.</summary>
    public string Text { get; } = text;
}
