// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// The names of services and of conditions, such as <c>sample.clock</c> and <c>clock.synchronized</c>.
/// </summary>
public static class ServiceName
{
    /// <summary>The greatest number of characters of a name.</summary>
    public const int MaxLength = 64;

    /// <summary>What <see cref="IsValid"/> accepts, for error messages.</summary>
    internal const string Rule = "at least two words separated by dots, such as 'sample.clock'. A word starts with a letter from a to z, and has only these letters, digits and single hyphens. The name has at most 64 characters";

    /// <summary>
    /// Checks a name: at least two words separated by dots, at most <see cref="MaxLength"/> characters. A word starts with a letter from <c>a</c> to <c>z</c> and has only
    /// these letters, digits and hyphens. A hyphen is between two others.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> if the name can be used.</returns>
    public static bool IsValid(string? name)
    {
        // The name of a service is also the name of folders and of a control group.
        if (name is null || name.Length > MaxLength) return false;
        int words = 0;
        char previous = '.';
        foreach (char c in name)
        {
            switch (c)
            {
                case >= 'a' and <= 'z':
                    if (previous == '.') words++;
                    break;
                case >= '0' and <= '9' when previous != '.':
                    break;
                case '-' or '.' when previous is not ('.' or '-'):
                    break;
                default:
                    return false;
            }
            previous = c;
        }
        return words >= 2 && previous is not ('.' or '-');
    }

    /// <summary>Checks the name of a permission, a class of devices or a target: one word, which starts with a letter from <c>a</c> to <c>z</c> and has only these letters, digits and hyphens.</summary>
    internal static bool IsWord(string? name)
    {
        if (name is null || name.Length is 0 or > MaxLength || name[0] is < 'a' or > 'z') return false;
        foreach (char c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) return false;
        }
        return true;
    }

    /// <summary>What <see cref="IsProgram"/> accepts, for error messages.</summary>
    internal const string ProgramRule = "It has only letters, digits and the characters '.', '-', '_' and '+', and starts with a letter or a digit";

    /// <summary>Checks the name of a program of the image, such as <c>mkfs.fat</c>. It is a file name, and never a path or an option.</summary>
    internal static bool IsProgram(string? name)
    {
        if (name is null || name.Length is 0 or > MaxLength || name[0] is '.' or '-' or '_' or '+') return false;
        foreach (char c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_' or '+')) return false;
        }
        return true;
    }
}
