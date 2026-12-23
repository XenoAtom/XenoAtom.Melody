// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.Packaging;

/// <summary>The version of a package, compared as NuGet does it: <c>1.2.0-beta.2</c> is lower than <c>1.2.0-beta.10</c>, which is lower than <c>1.2.0</c>. What follows a <c>+</c> does not count.</summary>
public sealed class PackageVersion : IComparable<PackageVersion>
{
    private const int MaxNumbers = 4;

    private readonly int[] _numbers;
    private readonly string[] _labels;

    private PackageVersion(int[] numbers, string[] labels)
    {
        _numbers = numbers;
        _labels = labels;
    }

    /// <summary>Reads a version.</summary>
    /// <param name="text">The text, with one to four numbers.</param>
    /// <returns>The version, or <see langword="null"/> when the text is not one.</returns>
    public static PackageVersion? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int metadata = text.IndexOf('+');
        if (metadata >= 0) text = text[..metadata];
        int prerelease = text.IndexOf('-');
        string[] labels = prerelease < 0 ? [] : text[(prerelease + 1)..].Split('.');
        if (Array.Exists(labels, static label => label.Length == 0 || !label.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-'))) return null;

        string[] parts = (prerelease < 0 ? text : text[..prerelease]).Split('.');
        if (parts.Length > MaxNumbers) return null;
        var numbers = new int[MaxNumbers];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        return new PackageVersion(numbers, labels);
    }

    /// <inheritdoc />
    public int CompareTo(PackageVersion? other)
    {
        if (other is null) return 1;
        int result = _numbers.AsSpan().SequenceCompareTo(other._numbers);
        if (result != 0) return result;
        if (_labels.Length == 0 || other._labels.Length == 0) return other._labels.Length.CompareTo(_labels.Length); // Without a label, it is the final version.
        for (int i = 0; i < Math.Min(_labels.Length, other._labels.Length); i++)
        {
            result = CompareLabels(_labels[i], other._labels[i]);
            if (result != 0) return result;
        }
        return _labels.Length.CompareTo(other._labels.Length);
    }

    private static int CompareLabels(string left, string right)
    {
        bool isLeftNumber = left.All(char.IsAsciiDigit), isRightNumber = right.All(char.IsAsciiDigit);
        if (isLeftNumber != isRightNumber) return isLeftNumber ? -1 : 1;
        if (!isLeftNumber) return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);

        // A label can have more digits than any type for numbers.
        string first = left.TrimStart('0'), second = right.TrimStart('0');
        return first.Length != second.Length ? first.Length.CompareTo(second.Length) : string.CompareOrdinal(first, second);
    }
}
