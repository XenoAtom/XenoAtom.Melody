// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// The value of a setting of a service on the kernel command line: <c>melody.set=&lt;group&gt;:&lt;path&gt;=&lt;text&gt;</c>.
/// </summary>
/// <param name="Group">The name of the group of settings, such as <c>melody.time</c>.</param>
/// <param name="Path">The path of the setting in the group, such as <c>servers</c> or <c>cards/52:54:00:12:34:56/address</c>. Whether the group has it is not known here.</param>
/// <param name="Text">The value as a text, which can be empty.</param>
public sealed record BootSetting(string Group, string Path, string Text)
{
    /// <summary>
    /// Reads <c>&lt;group&gt;:&lt;path&gt;=&lt;text&gt;</c>. A value with spaces is in quotes, or all of the text is.
    /// </summary>
    /// <returns>The setting, or <see langword="null"/> if the text is not one.</returns>
    internal static BootSetting? Parse(string text)
    {
        // A path can have more colons, as in a hardware address, but no equals sign. The value can have both.
        int colon = text.IndexOf(':');
        int equals = text.IndexOf('=', colon + 1);
        if (colon < 0 || equals < 0) return null;

        string group = text[..colon];
        string path = text[(colon + 1)..equals];
        string value = BootConfig.Unquote(text[(equals + 1)..]);
        return ServiceName.IsValid(group) && SettingPath.Parse(path) is not null && !value.Any(char.IsControl) ? new BootSetting(group, path, value) : null;
    }

    /// <summary>Describes a text that <see cref="Parse"/> refuses, for the log. Whoever reads the log may not have the right to read the settings, so what may be the value or the key of an entry is left out.</summary>
    /// <returns>The kernel parameter with the group and the first name of the path, or only <c>melody.set</c> when nothing shows where the value begins.</returns>
    internal static string DescribeInvalid(string text) => text.Contains('=') ? $"melody.set={text[..text.IndexOfAny(['=', '/'])]}" : "melody.set";
}
