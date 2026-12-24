// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// The value of a setting of a service on the kernel command line: <c>melody.set=&lt;service&gt;:&lt;name&gt;=&lt;value&gt;</c>.
/// </summary>
/// <param name="Service">The id of the service, such as <c>melody.time</c>.</param>
/// <param name="Name">The name of the setting, such as <c>servers</c>. Whether the service has it is not known here.</param>
/// <param name="Value">The value, which can be empty.</param>
public sealed record BootSetting(string Service, string Name, string Value)
{
    /// <summary>
    /// Reads <c>&lt;service&gt;:&lt;name&gt;=&lt;value&gt;</c>. A value with spaces is in quotes, or all of the text is.
    /// </summary>
    /// <returns>The setting, or <see langword="null"/> if the text is not one.</returns>
    internal static BootSetting? Parse(string text)
    {
        // Only the value can have more colons and equals signs.
        int colon = text.IndexOf(':');
        int equals = text.IndexOf('=', colon + 1);
        if (colon < 0 || equals < 0) return null;

        string service = text[..colon];
        string name = text[(colon + 1)..equals];
        string value = BootConfig.Unquote(text[(equals + 1)..]);
        return ServiceName.IsValid(service) && ServiceName.IsWord(name) && SettingDefinition.FindValueProblem(value) is null ? new BootSetting(service, name, value) : null;
    }

    /// <summary>Describes a text that <see cref="Parse"/> refuses, for the log. Whoever reads the log may not have the right to read the settings, so what may be the value is left out.</summary>
    /// <returns>The kernel parameter up to the name of the setting, or only <c>melody.set</c> when nothing shows where the value begins.</returns>
    internal static string DescribeInvalid(string text)
    {
        int equals = text.IndexOf('=');
        return equals < 0 ? "melody.set" : $"melody.set={text[..equals]}";
    }
}
