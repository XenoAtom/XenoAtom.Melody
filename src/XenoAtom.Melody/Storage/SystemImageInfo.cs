// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// Describes one version of the system: the content of <c>image.json</c>. The image builder writes it, and each copy of the system
/// on a disk has it beside its kernel.
/// </summary>
/// <param name="Format">The version of this description, <see cref="CurrentFormat"/>.</param>
/// <param name="Version">The version of Melody, for people.</param>
/// <param name="Generation">The generation of System in the read-only image.</param>
/// <param name="Architecture"><c>x64</c> or <c>arm64</c>.</param>
/// <param name="CommandLine">The kernel command line. The boot loader adds what belongs to the machine, the disk and the copy.</param>
/// <param name="Os">The read-only image.</param>
/// <param name="Kernel">The kernel.</param>
/// <param name="Initramfs">The initramfs.</param>
public sealed record SystemImageInfo(
    int Format,
    string Version,
    string Generation,
    string Architecture,
    string CommandLine,
    SystemImageFile Os,
    SystemImageFile Kernel,
    SystemImageFile Initramfs)
{
    /// <summary>The name of the read-only image in the output folder of the image builder. On a disk, it is a partition.</summary>
    public const string OsFileName = "melody-os.erofs";

    /// <summary>The only version of the description.</summary>
    public const int CurrentFormat = 1;

    /// <summary>Gets the name of the architecture of this machine, as <see cref="Architecture"/> has it.</summary>
    public static string CurrentArchitecture => LinuxRuntimeInfo.CurrentArchitecture == LinuxArchitecture.Arm64 ? "arm64" : "x64";

    /// <summary>Gets whether the image has the drivers and the firmware of real machines, and not only those of a virtual one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasHardware { get; init; }

    /// <summary>
    /// Reads a description.
    /// </summary>
    /// <param name="json">The content of <c>image.json</c>.</param>
    /// <exception cref="InvalidDataException">The content is not a complete description that this version of Melody knows.</exception>
    public static SystemImageInfo Parse(ReadOnlySpan<byte> json)
    {
        SystemImageInfo? info;
        try
        {
            info = JsonSerializer.Deserialize(json, SystemImageJsonContext.Default.SystemImageInfo);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{SystemDiskLayout.ImageInfoFileName} is not valid JSON: {exception.Message}", exception);
        }

        if (info is null) throw new InvalidDataException($"{SystemDiskLayout.ImageInfoFileName} is empty.");
        if (info.Format != CurrentFormat) throw new InvalidDataException($"{SystemDiskLayout.ImageInfoFileName} has the unknown format {info.Format}.");
        if (string.IsNullOrWhiteSpace(info.Version) || !GenerationStore.IsValidGenerationId(info.Generation) || info.Architecture is not ("x64" or "arm64") ||
            !IsValid(info.Os) || !IsValid(info.Kernel) || !IsValid(info.Initramfs))
            throw new InvalidDataException($"{SystemDiskLayout.ImageInfoFileName} is incomplete.");
        if (SystemDiskLayout.FindCommandLineProblem(info.CommandLine) is { } problem) throw new InvalidDataException($"{SystemDiskLayout.ImageInfoFileName} cannot be used: {problem}");
        return info;
    }

    /// <summary>
    /// Creates the content of <c>image.json</c>.
    /// </summary>
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, SystemImageJsonContext.Default.SystemImageInfo);

    private static bool IsValid(SystemImageFile? file)
        => file is { Length: > 0, Sha256.Length: 64 } && !file.Sha256.AsSpan().ContainsAnyExcept("0123456789abcdef");
}

/// <summary>
/// The length and the hash of one file of an image.
/// </summary>
/// <param name="Length">The length in bytes.</param>
/// <param name="Sha256">The SHA-256 of the content, in lowercase hexadecimal.</param>
public sealed record SystemImageFile(long Length, string Sha256)
{
    /// <summary>
    /// Describes a content.
    /// </summary>
    /// <param name="content">A stream at the start of the content. It is read to its end.</param>
    public static SystemImageFile FromStream(Stream content)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        long length = 0;
        for (int read; (read = content.Read(buffer)) > 0; length += read) hash.AppendData(buffer, 0, read);
        return new SystemImageFile(length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>
    /// Describes a content in memory.
    /// </summary>
    /// <param name="content">The content.</param>
    public static SystemImageFile FromBytes(ReadOnlySpan<byte> content) => new(content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
}
