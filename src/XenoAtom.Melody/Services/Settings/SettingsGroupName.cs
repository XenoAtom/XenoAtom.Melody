// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The names of groups of settings. A group has the id of its service, such as <c>melody.network</c>, or this id and one more word, such as <c>melody.network.wifi</c>.
/// </summary>
internal static class SettingsGroupName
{
    /// <summary>The word for the group that is named after its service. No other group can have it, so that no two groups share a file.</summary>
    internal const string MainWord = "main";

    /// <summary>What <see cref="FindWord"/> accepts, for error messages.</summary>
    internal const string Rule = "A group has the id of its service, or this id and one more word, such as 'sample.clock' and 'sample.clock.display'. The word 'main' is reserved, and a name has at most 64 characters";

    /// <summary>Finds the word that tells a group from the other ones of its service.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="group">The name of the group.</param>
    /// <returns>The word, which is <see cref="MainWord"/> for the group that is named after the service, or <see langword="null"/> when the group cannot belong to the service.</returns>
    internal static string? FindWord(string service, string? group)
    {
        if (group is null || !ServiceName.IsValid(group) || !group.StartsWith(service, StringComparison.Ordinal)) return null;
        if (group.Length == service.Length) return MainWord;
        if (group[service.Length] != '.') return null;
        string word = group.Substring(service.Length + 1);
        return word == MainWord || word.IndexOf('.') >= 0 ? null : word;
    }
}
