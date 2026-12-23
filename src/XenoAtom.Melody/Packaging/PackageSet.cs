// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Packaging;

/// <summary>
/// All installed packages of a machine at one time: the content of a file such as <c>sets/7.json</c>. Each installation, removal and update creates another one, and <c>undo</c> goes back to
/// <see cref="Previous"/>. The set 0 has no packages and no file.
/// </summary>
/// <param name="Format">The version of this description, <see cref="KnownFormat"/>.</param>
/// <param name="Number">The number of the set.</param>
/// <param name="Previous">The number of the set from which it was made.</param>
/// <param name="Time">When it was made.</param>
/// <param name="Reason">What was done, for people, such as <c>install sample.clock 1.2.0</c>.</param>
/// <param name="Packages">The packages, sorted by their id.</param>
public sealed record PackageSet(int Format, int Number, int Previous, DateTimeOffset Time, string Reason, PackageEntry[] Packages)
{
    /// <summary>The format that this version of Melody reads and writes.</summary>
    public const int KnownFormat = 1;

    /// <summary>The most bytes that a set can have: it has to fit into one message of 64 KiB.</summary>
    public const int MaxLength = 60 * 1024;

    /// <summary>The most characters of an accepted right, and of the reason.</summary>
    private const int MaxTextLength = 256;

    /// <summary>Gets the set without packages, which a new machine has.</summary>
    public static PackageSet Empty { get; } = new(KnownFormat, 0, 0, DateTimeOffset.UnixEpoch, string.Empty, []);

    /// <summary>Finds a package.</summary>
    /// <param name="id">The id of the package.</param>
    /// <returns>The package, or <see langword="null"/>.</returns>
    public PackageEntry? Find(string id) => Array.Find(Packages, package => package.Id == id);

    /// <summary>Reads a set.</summary>
    /// <param name="json">The content of its file.</param>
    /// <returns>The set. All its values are possible.</returns>
    /// <exception cref="InvalidDataException">The content cannot be used. The message tells why.</exception>
    public static PackageSet Parse(ReadOnlySpan<byte> json)
    {
        PackageSet? set;
        try
        {
            // First, because another format can have anything.
            int format = JsonSerializer.Deserialize(json, PackageSetJson.Default.ManifestFormat)?.Format ?? 0;
            if (format != KnownFormat) throw new InvalidDataException($"The set of packages has the format {format}. This version of Melody reads the format {KnownFormat}.");
            set = JsonSerializer.Deserialize(json, PackageSetJson.Default.PackageSet);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"The set of packages cannot be read: {exception.Message}", exception);
        }
        if (set!.FindProblem() is { } problem) throw new InvalidDataException($"The set of packages is not valid: {problem}");
        return set;
    }

    /// <summary>Gets the content of the file.</summary>
    /// <returns>JSON with indentation.</returns>
    /// <exception cref="InvalidDataException">A value is not possible, or the set is too large. The message tells what to do.</exception>
    public byte[] ToJson()
    {
        if (FindProblem() is { } problem) throw new InvalidDataException(problem);
        return JsonSerializer.SerializeToUtf8Bytes(this, PackageSetJson.Default.PackageSet);
    }

    /// <summary>Finds the first value that is not possible.</summary>
    /// <returns>What is wrong, or <see langword="null"/>.</returns>
    public string? FindProblem()
    {
        if (Format != KnownFormat) return $"It has the format {Format}, and not {KnownFormat}.";
        if (Number < 0 || Previous < 0 || (Previous >= Number && Number > 0)) return $"The set {Number} cannot come after the set {Previous}.";
        if (!IsText(Reason)) return "It has no reason that can be shown.";
        if (Packages is null) return "It has no list of packages.";
        if (Number == 0 && (Previous != 0 || Packages.Length != 0)) return "The set 0 has no packages, and comes after no other set.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var users = new HashSet<int>();
        foreach (PackageEntry? package in Packages)
        {
            if (package is null) return "A package is null.";
            if (!ServiceName.IsValid(package.Id)) return $"'{package.Id}' is not the id of a package. It needs {ServiceName.Rule}.";
            if (!ServiceManifest.IsVersion(package.Version) || PackageVersion.Parse(package.Version) is null) return $"'{package.Version}' of {package.Id} is not a version such as '1.2.0'.";
            if (!FileHash.IsValid(package.Sha256)) return $"'{package.Sha256}' of {package.Id} is not a SHA-256.";
            if (package.User is < PackageEntry.FirstUser or > PackageEntry.LastUser) return $"{package.Id} has the user id {package.User}. It has to be from {PackageEntry.FirstUser} to {PackageEntry.LastUser}.";
            if (!PackageSource.IsValid(package.Source)) return $"'{package.Source}' is not a source of {package.Id}.";
            if (package.Accepted is null || !Array.TrueForAll(package.Accepted, IsText)) return $"{package.Id} has an accepted right that is not one.";
            if (!ids.Add(package.Id)) return $"The package {package.Id} is there twice.";
            if (!users.Add(package.User)) return $"Two packages have the user id {package.User}.";
        }

        int length = JsonSerializer.SerializeToUtf8Bytes(this, PackageSetJson.Default.PackageSet).Length;
        return length > MaxLength ? $"The machine has too many packages: their list has {length} bytes, and at most {MaxLength} are possible. Remove a package first." : null;

        static bool IsText(string? text) => text is { Length: <= MaxTextLength } && !text.Any(char.IsControl);
    }
}

/// <summary>An installed package.</summary>
/// <param name="Id">The id of the package, which is the one of its service.</param>
/// <param name="Version">Its version.</param>
/// <param name="Sha256">The SHA-256 of the package file, as 64 hexadecimal digits in lower case.</param>
/// <param name="User">The user under which its service runs. It stays the same as long as the machine knows the package, because the data of the service belongs to it. The service of the image that a
/// package replaces keeps its own user.</param>
/// <param name="Source">Who vouches for the package, see <see cref="PackageSource"/>.</param>
/// <param name="Accepted">The names of the rights that a person has accepted.</param>
public sealed record PackageEntry(string Id, string Version, string Sha256, int User, string Source, string[] Accepted)
{
    /// <summary>The first and the last user of an installed package. Those of the image are below, and those of apps for one person above.</summary>
    public const int FirstUser = 1_000_001, LastUser = 1_099_999;
}

/// <summary>The types of a set.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PackageSet))]
[JsonSerializable(typeof(ManifestFormat))]
internal sealed partial class PackageSetJson : JsonSerializerContext;
