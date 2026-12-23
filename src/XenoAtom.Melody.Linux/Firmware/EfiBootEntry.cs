// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Linux.Firmware;

/// <summary>
/// A partition with a GUID, as a UEFI firmware finds it on any disk.
/// </summary>
/// <param name="Number">Its number in the partition table, from 1.</param>
/// <param name="FirstSector">Its first sector, in sectors of the disk.</param>
/// <param name="SectorCount">Its length, in sectors of the disk.</param>
/// <param name="Id">Its own GUID, not the one of its type.</param>
public readonly record struct EfiPartition(uint Number, ulong FirstSector, ulong SectorCount, Guid Id);

/// <summary>
/// An entry in the boot menu of a UEFI firmware that starts a file on a partition: the content of a variable <c>Boot####</c>, which the specification calls <c>EFI_LOAD_OPTION</c>.
/// </summary>
/// <param name="Description">The name in the boot menu.</param>
/// <param name="Partition">The partition with the file.</param>
/// <param name="File">The path of the file, with <c>\</c> and from the root of the partition.</param>
public sealed record EfiBootEntry(string Description, EfiPartition Partition, string File)
{
    /// <summary>The GUID of the variables that the specification itself defines, such as <c>BootOrder</c>.</summary>
    public static readonly Guid GlobalVendor = new("8be4df61-93ca-11d2-aa0d-00e098032b8c");

    /// <summary>The variable with the order in which the firmware tries its entries: two bytes for each number.</summary>
    internal const string OrderVariable = "BootOrder";

    private const uint Active = 1;
    private const int HeaderLength = sizeof(uint) + sizeof(ushort), NodeHeaderLength = 4, PartitionNodeLength = 42;
    private const byte MediaType = 4, PartitionSubtype = 1, FileSubtype = 4, EndType = 0x7F, EndSubtype = 0xFF, GptFormat = 2, GuidSignature = 2;

    /// <summary>
    /// Gets the path that a firmware starts from a disk without an entry, such as <c>\EFI\BOOT\BOOTX64.EFI</c>.
    /// </summary>
    /// <param name="architecture">The architecture of the machine.</param>
    /// <returns>The path of the file, for <see cref="File"/>.</returns>
    /// <exception cref="PlatformNotSupportedException">Melody does not run on this architecture.</exception>
    public static string GetDefaultFile(Architecture architecture) => architecture switch
    {
        Architecture.X64 => @"\EFI\BOOT\BOOTX64.EFI",
        Architecture.Arm64 => @"\EFI\BOOT\BOOTAA64.EFI",
        _ => throw new PlatformNotSupportedException($"There is no boot loader for {architecture}."),
    };

    /// <summary>
    /// Gets the content of the variable. The entry is active.
    /// </summary>
    /// <returns>The bytes, without the attributes of the variable.</returns>
    /// <exception cref="InvalidOperationException">A text is empty or has a zero, or the entry is longer than <see cref="EfiVariables.MaxValueLength"/>.</exception>
    public byte[] ToBytes()
    {
        if (Description.Length == 0 || File.Length == 0 || Description.Contains('\0') || File.Contains('\0')) throw new InvalidOperationException("The description and the file of a boot entry need a text without a zero.");
        int descriptionLength = GetLength(Description), fileNodeLength = NodeHeaderLength + GetLength(File), pathLength = PartitionNodeLength + fileNodeLength + NodeHeaderLength;
        int length = HeaderLength + descriptionLength + pathLength;
        if (length > EfiVariables.MaxValueLength) throw new InvalidOperationException($"The boot entry has {length} bytes, and at most {EfiVariables.MaxValueLength} are possible.");

        var content = new byte[length];
        Span<byte> rest = content;
        BinaryPrimitives.WriteUInt32LittleEndian(rest, Active);
        BinaryPrimitives.WriteUInt16LittleEndian(rest[sizeof(uint)..], (ushort)pathLength);
        rest = rest[HeaderLength..];
        Encoding.Unicode.GetBytes(Description, rest);
        rest = rest[descriptionLength..];

        WriteNodeHeader(rest, MediaType, PartitionSubtype, PartitionNodeLength);
        BinaryPrimitives.WriteUInt32LittleEndian(rest[4..], Partition.Number);
        BinaryPrimitives.WriteUInt64LittleEndian(rest[8..], Partition.FirstSector);
        BinaryPrimitives.WriteUInt64LittleEndian(rest[16..], Partition.SectorCount);
        Partition.Id.TryWriteBytes(rest[24..]);
        rest[40] = GptFormat;
        rest[41] = GuidSignature;
        rest = rest[PartitionNodeLength..];

        WriteNodeHeader(rest, MediaType, FileSubtype, fileNodeLength);
        Encoding.Unicode.GetBytes(File, rest[NodeHeaderLength..]);
        WriteNodeHeader(rest[fileNodeLength..], EndType, EndSubtype, NodeHeaderLength);
        return content;
    }

    /// <summary>
    /// Reads the content of a variable <c>Boot####</c>.
    /// </summary>
    /// <param name="content">The bytes, without the attributes of the variable.</param>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="false"/> when it starts something else than a file on a partition with a GUID, for example a network card, or when it is damaged.</returns>
    public static bool TryParse(ReadOnlySpan<byte> content, [NotNullWhen(true)] out EfiBootEntry? entry)
    {
        entry = null;
        if (content.Length < HeaderLength) return false;
        int pathLength = BinaryPrimitives.ReadUInt16LittleEndian(content[sizeof(uint)..]);
        if (!TryReadText(content[HeaderLength..], out string? description, out int descriptionLength)) return false;
        ReadOnlySpan<byte> path = content[(HeaderLength + descriptionLength)..];
        if (path.Length < pathLength) return false;
        path = path[..pathLength]; // What follows is for the program that is started.

        if (!TryReadNode(ref path, MediaType, PartitionSubtype, out ReadOnlySpan<byte> node) || node.Length != PartitionNodeLength - NodeHeaderLength || node[36] != GptFormat || node[37] != GuidSignature) return false;
        var partition = new EfiPartition(BinaryPrimitives.ReadUInt32LittleEndian(node), BinaryPrimitives.ReadUInt64LittleEndian(node[4..]), BinaryPrimitives.ReadUInt64LittleEndian(node[12..]), new Guid(node.Slice(20, 16)));
        if (!TryReadNode(ref path, MediaType, FileSubtype, out node) || !TryReadText(node, out string? file, out int fileLength) || fileLength != node.Length) return false;
        if (!TryReadNode(ref path, EndType, EndSubtype, out node) || !node.IsEmpty || !path.IsEmpty) return false;
        entry = new EfiBootEntry(description, partition, file);
        return true;
    }

    /// <summary>
    /// Stores the entry in the firmware of this machine, and makes it the first one that the firmware tries. An entry with the same description for the same partition is replaced. All others stay, and
    /// keep their order behind it.
    /// </summary>
    /// <returns>The number of the entry, the <c>####</c> of its variable, or the error of the firmware. The order is written last, so a failure leaves the machine starting as before.</returns>
    /// <exception cref="InvalidOperationException">The entry has no content that can be stored, see <see cref="ToBytes"/>.</exception>
    public LinuxResult<ushort> StoreFirst() => StoreFirst(FirmwareStore.Instance);

    internal LinuxResult<ushort> StoreFirst(IStore store)
    {
        byte[] content = ToBytes();
        LinuxResult<string[]> listed = store.GetNames();
        if (!listed.TryGetValue(out string[]? names)) return listed.Error;

        // Without the variable, the firmware has no order yet.
        LinuxResult<byte[]> stored = store.Read(OrderVariable);
        if (stored.IsError && stored.Error != LinuxError.NoSuchFileOrDirectory) return stored.Error;
        byte[] order = stored.IsSuccess ? stored.Value : [];

        var used = new HashSet<ushort>();
        for (int i = 0; i + 1 < order.Length; i += 2) used.Add(BinaryPrimitives.ReadUInt16LittleEndian(order.AsSpan(i)));
        ushort? number = null;
        bool isStored = false;
        foreach (string name in names.Order(StringComparer.Ordinal))
        {
            if (!TryParseName(name, out ushort other)) continue;
            used.Add(other);
            if (number is not null) continue;
            LinuxResult<byte[]> read = store.Read(name);
            if (!read.TryGetValue(out byte[]? existing) || !TryParse(existing, out EfiBootEntry? entry) || entry.Description != Description || entry.Partition.Id != Partition.Id) continue;
            number = other;
            isStored = existing.AsSpan().SequenceEqual(content);
        }

        if (number is null)
        {
            for (int candidate = 0; candidate <= ushort.MaxValue && number is null; candidate++)
            {
                if (!used.Contains((ushort)candidate)) number = (ushort)candidate;
            }
            if (number is null) return LinuxError.NoSpaceLeft;
        }

        // Each write wears the flash memory of the firmware, so what is right stays.
        if (!isStored && store.Write(GetName(number.Value), content) is { IsError: true } failed) return failed.Error;

        var first = new List<byte> { (byte)number.Value, (byte)(number.Value >> 8) };
        for (int i = 0; i + 1 < order.Length; i += 2)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(order.AsSpan(i)) != number) first.AddRange(order.AsSpan(i, 2));
        }
        byte[] changed = [.. first];
        if (!changed.AsSpan().SequenceEqual(order) && store.Write(OrderVariable, changed) is { IsError: true } refused) return refused.Error;
        return LinuxResult<ushort>.Success(number.Value);
    }

    /// <summary>Gets the name of the variable of an entry, such as <c>Boot001A</c>.</summary>
    internal static string GetName(ushort number) => string.Create(CultureInfo.InvariantCulture, $"Boot{number:X4}");

    private static bool TryParseName(string name, out ushort number)
    {
        number = 0;
        return name.Length == 8 && name.StartsWith("Boot", StringComparison.Ordinal) && ushort.TryParse(name.AsSpan(4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>Gets the length of a text in UTF-16 with its zero.</summary>
    private static int GetLength(string text) => (text.Length + 1) * sizeof(char);

    private static void WriteNodeHeader(Span<byte> node, byte type, byte subtype, int length)
    {
        node[0] = type;
        node[1] = subtype;
        BinaryPrimitives.WriteUInt16LittleEndian(node[2..], (ushort)length);
    }

    private static bool TryReadNode(ref ReadOnlySpan<byte> path, byte type, byte subtype, out ReadOnlySpan<byte> content)
    {
        content = default;
        if (path.Length < NodeHeaderLength || path[0] != type || path[1] != subtype) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(path[2..]);
        if (length < NodeHeaderLength || length > path.Length) return false;
        content = path[NodeHeaderLength..length];
        path = path[length..];
        return true;
    }

    private static bool TryReadText(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? text, out int length)
    {
        for (int i = 0; i + 1 < bytes.Length; i += 2)
        {
            if (bytes[i] != 0 || bytes[i + 1] != 0) continue;
            text = Encoding.Unicode.GetString(bytes[..i]);
            length = i + 2;
            return true;
        }
        text = null;
        length = 0;
        return false;
    }

    /// <summary>The variables with the GUID <see cref="GlobalVendor"/>. A test has them in memory.</summary>
    internal interface IStore
    {
        LinuxResult<string[]> GetNames();

        LinuxResult<byte[]> Read(string name);

        LinuxResult Write(string name, byte[] value);
    }

    private sealed class FirmwareStore : IStore
    {
        internal static readonly FirmwareStore Instance = new();

        public LinuxResult<string[]> GetNames() => EfiVariables.GetNames(GlobalVendor);

        public LinuxResult<byte[]> Read(string name) => EfiVariables.Read(name, GlobalVendor);

        public LinuxResult Write(string name, byte[] value) => EfiVariables.Write(name, GlobalVendor, value);
    }
}
