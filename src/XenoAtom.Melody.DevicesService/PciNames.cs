// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.DevicesService;

/// <summary>The names of cards, from the list of all makers that the image has. The file is only read for a card that nobody has asked for before.</summary>
/// <param name="path">The file <c>pci.ids</c>.</param>
internal sealed class PciNames(string path)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string?> _found = new(StringComparer.Ordinal);

    /// <summary>Finds names. From any thread.</summary>
    /// <param name="ids">The numbers of the maker and the card, such as <c>8086:15f3</c>.</param>
    /// <returns>The names by these numbers. A card that is not in the list has the name of its maker, or is missing.</returns>
    internal Dictionary<string, string> Find(IReadOnlyCollection<string> ids)
    {
        lock (_gate)
        {
            HashSet<string> wanted = [.. ids.Where(id => !_found.ContainsKey(id))];
            if (wanted.Count > 0) Read(wanted);
            return ids.Distinct(StringComparer.Ordinal).Where(id => _found[id] is not null).ToDictionary(static id => id, id => _found[id]!, StringComparer.Ordinal);
        }
    }

    // A maker is a line such as "8086  Intel Corporation". Its cards follow, with a tab before them, and their variants with two.
    private void Read(HashSet<string> wanted)
    {
        const int NumberLength = 4, NameStart = NumberLength + 2;
        foreach (string id in wanted) _found[id] = null;
        HashSet<string> makers = [.. wanted.Select(static id => id[..NumberLength])];
        ILookup<string, string> cards = wanted.ToLookup(static id => id[..NumberLength], StringComparer.Ordinal);
        try
        {
            string? maker = null;
            foreach (string line in File.ReadLines(path))
            {
                if (line.StartsWith("C ", StringComparison.Ordinal)) break; // The classes of devices are at the end.
                if (line.Length <= NameStart || line[0] == '#') continue;
                if (line[0] != '\t')
                {
                    maker = makers.Contains(line[..NumberLength]) ? line[..NumberLength] : null;
                    if (maker is null) continue;
                    foreach (string id in cards[maker]) _found[id] = line[NameStart..];
                }
                else if (maker is not null && line[1] != '\t' && $"{maker}:{line.AsSpan(1, NumberLength)}" is var id && wanted.Contains(id))
                {
                    _found[id] = line[(1 + NameStart)..];
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The numbers are still there.
        }
    }
}
