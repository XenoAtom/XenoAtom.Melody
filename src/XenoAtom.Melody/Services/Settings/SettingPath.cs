// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The path of a setting in its group: the names as in JSON with <c>/</c> between them, such as <c>cards/52:54:00:12:34:56/address</c>. In a name, <c>~1</c> stands for <c>/</c> and <c>~0</c> for <c>~</c>.
/// </summary>
internal static class SettingPath
{
    /// <summary>The greatest number of characters of a name or of a key.</summary>
    internal const int MaxNameLength = 64;

    /// <summary>What <see cref="IsName"/> accepts, for error messages.</summary>
    internal const string NameRule = "1 to 64 characters, and no control characters and no '='";

    /// <summary>Checks the name of a setting or the key of an entry. The kernel command line ends a path at the first equals sign.</summary>
    internal static bool IsName(string name)
    {
        if (name.Length is 0 or > MaxNameLength) return false;
        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]) || name[i] == '=') return false;
            if (!char.IsSurrogate(name[i])) continue;

            // Half of a character cannot be written as UTF-8.
            if (i + 1 == name.Length || !char.IsSurrogatePair(name[i], name[i + 1])) return false;
            i++;
        }
        return true;
    }

    /// <summary>Reads a path.</summary>
    /// <returns>Its names, at least one, or <see langword="null"/> if it is not a path.</returns>
    internal static string[]? Parse(string path)
    {
        string[] names = path.Split('/');
        for (int i = 0; i < names.Length; i++)
        {
            if (Unescape(names[i]) is not { } name || !IsName(name)) return null;
            names[i] = name;
        }
        return names;
    }

    /// <summary>Writes a path.</summary>
    internal static string Join(IEnumerable<string> names) => string.Join("/", names.Select(Escape));

    /// <summary>Adds a name to a path, which can be empty.</summary>
    internal static string Append(string path, string name) => path.Length == 0 ? Escape(name) : $"{path}/{Escape(name)}";

    private static string Escape(string name) => name.Replace("~", "~0").Replace("/", "~1");

    private static string? Unescape(string text)
    {
        if (text.IndexOf('~') < 0) return text;
        var name = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '~')
            {
                name.Append(text[i]);
                continue;
            }
            i++;
            if (i == text.Length || text[i] is not ('0' or '1')) return null;
            name.Append(text[i] == '0' ? '~' : '/');
        }
        return name.ToString();
    }
}
