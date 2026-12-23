// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Melody.UpdateService;

/// <summary>An entry of a package file.</summary>
/// <param name="Name">Its path as it is written, with <c>/</c>. A folder ends with <c>/</c>.</param>
/// <param name="IsCompressed">Whether it is compressed with deflate. Otherwise it is stored as it is.</param>
/// <param name="HasDescriptor">Whether its sizes follow its data again.</param>
/// <param name="CompressedLength">The bytes of its data in the file.</param>
/// <param name="Length">The bytes of its content.</param>
/// <param name="Crc32">The CRC-32 of its content.</param>
/// <param name="LocalHeaderOffset">Where its local header begins in the file.</param>
/// <param name="DataOffset">Where its data begins in the file.</param>
/// <param name="End">Where it ends in the file, after its data and its descriptor.</param>
/// <param name="RecordOffset">Where its record begins in the central directory.</param>
/// <param name="RecordLength">The bytes of its record in the central directory.</param>
internal sealed record ArchiveEntry(string Name, bool IsCompressed, bool HasDescriptor, long CompressedLength, long Length, uint Crc32, long LocalHeaderOffset, long DataOffset, long End, int RecordOffset, int RecordLength)
{
    /// <summary>Gets whether it is a folder, which has no content.</summary>
    public bool IsFolder => Name.EndsWith('/');
}

/// <summary>
/// Reads a package file, which is a zip file, and believes nothing in it before it has checked it. The signature and the content are read with this one reader, so that both see the same entries: a second
/// reader could find other ones in the same bytes.
/// </summary>
/// <remarks>
/// Only what NuGet writes is accepted: no zip64, no encryption, no comment, deflate or nothing, each entry once and in its own place. The sizes in the file are only believed after they were checked
/// against the length of the file, and an entry that has more content than it says is refused while it is read.
/// </remarks>
internal sealed class PackageArchive
{
    /// <summary>The most bytes of a package file.</summary>
    public const long MaxFileLength = 1L << 30;

    /// <summary>The most entries of a package file.</summary>
    public const int MaxEntries = 10_000;

    /// <summary>The most bytes of a name, and of one part of it, as Linux allows them.</summary>
    public const int MaxNameLength = 1024, MaxNamePartLength = 255;

    private const int MaxCentralDirectoryLength = 8 << 20;
    private const int EndRecordLength = 22, LocalHeaderLength = 30, RecordHeaderLength = 46;
    private const uint EndSignature = 0x06054b50, RecordSignature = 0x02014b50, LocalSignature = 0x04034b50, DescriptorSignature = 0x08074b50;
    private const int Stored = 0, Deflated = 8;
    private const int EncryptedFlag = 1 << 0, DescriptorFlag = 1 << 3, StrongEncryptionFlag = 1 << 6, Utf8Flag = 1 << 11, MaskedHeadersFlag = 1 << 13;
    private const int UnixHost = 3, MacHost = 19, Zip64Field = 0x0001, UnicodePathField = 0x7075;
    private const int TypeMask = 0xF000, RegularType = 0x8000, FolderType = 0x4000;

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly uint[] s_crcTable = CreateCrcTable();

    private readonly SafeFileHandle _file;
    private readonly byte[] _centralDirectory;
    private readonly byte[] _endRecord;

    private PackageArchive(SafeFileHandle file, long centralDirectoryOffset, byte[] centralDirectory, byte[] endRecord, ArchiveEntry[] entries)
    {
        _file = file;
        CentralDirectoryOffset = centralDirectoryOffset;
        _centralDirectory = centralDirectory;
        _endRecord = endRecord;
        Entries = entries;
    }

    /// <summary>Gets where the central directory begins in the file.</summary>
    public long CentralDirectoryOffset { get; }

    /// <summary>Gets the central directory.</summary>
    public ReadOnlySpan<byte> CentralDirectory => _centralDirectory;

    /// <summary>Gets the record at the end of the file.</summary>
    public ReadOnlySpan<byte> EndRecord => _endRecord;

    /// <summary>Gets the entries, in the order of the central directory.</summary>
    public IReadOnlyList<ArchiveEntry> Entries { get; }

    /// <summary>Reads the table of a package file and checks it.</summary>
    /// <param name="file">The file, open to read. Nobody else may change it while it is used.</param>
    /// <returns>The archive.</returns>
    /// <exception cref="InvalidDataException">The file is not a zip file that a package can be. The message tells why.</exception>
    public static PackageArchive Open(SafeFileHandle file)
    {
        ArgumentNullException.ThrowIfNull(file);
        long length = RandomAccess.GetLength(file);
        if (length > MaxFileLength) throw new InvalidDataException($"It has {length} bytes, and a package has at most {MaxFileLength} bytes.");
        if (length < EndRecordLength) throw new InvalidDataException("It is too short to be a zip file.");

        // Without a comment, the record is at the very end: a comment could contain another one.
        byte[] end = new byte[EndRecordLength];
        ReadExactly(file, end, length - EndRecordLength);
        if (BinaryPrimitives.ReadUInt32LittleEndian(end) != EndSignature) throw new InvalidDataException("It is not a zip file without a comment: its last bytes are not the end of a central directory.");
        if (U16(end, 20) != 0) throw new InvalidDataException("Its end record says that a comment follows: another reader would look for another end record before it.");
        int disk = U16(end, 4), centralDisk = U16(end, 6), diskEntries = U16(end, 8), count = U16(end, 10);
        long size = U32(end, 12), offset = U32(end, 16);
        if (disk != 0 || centralDisk != 0 || diskEntries != count) throw new InvalidDataException("It is a zip file on several disks.");
        if (count == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF) throw new InvalidDataException("It is a zip64 file. A package has at most 10,000 files and 1 GiB.");
        if (count > MaxEntries) throw new InvalidDataException($"It has {count} entries, and a package has at most {MaxEntries}.");
        if (size > MaxCentralDirectoryLength) throw new InvalidDataException($"Its central directory has {size} bytes, and at most {MaxCentralDirectoryLength} are possible.");
        if (offset + size != length - EndRecordLength) throw new InvalidDataException("Its central directory does not end where the end record begins.");

        byte[] directory = new byte[size];
        ReadExactly(file, directory, offset);
        var entries = new ArchiveEntry[count];
        int position = 0;
        for (int i = 0; i < count; i++)
        {
            entries[i] = ReadRecord(file, directory, ref position, offset);
        }
        if (position != directory.Length) throw new InvalidDataException("Its central directory has more bytes than its entries.");
        CheckNames(entries);
        CheckPlaces(entries, offset);
        return new PackageArchive(file, offset, directory, end, entries);
    }

    /// <summary>Finds an entry.</summary>
    /// <param name="name">Its exact name.</param>
    /// <returns>The entry, or <see langword="null"/>.</returns>
    public ArchiveEntry? Find(string name)
    {
        foreach (ArchiveEntry entry in Entries)
        {
            if (entry.Name == name) return entry;
        }
        return null;
    }

    /// <summary>Reads the whole content of a small entry.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="maxLength">The most bytes that it may have.</param>
    /// <returns>The content.</returns>
    /// <exception cref="InvalidDataException">The entry is larger, or its data is damaged.</exception>
    public byte[] ReadAll(ArchiveEntry entry, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Length > maxLength) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' has {entry.Length} bytes, and at most {maxLength} are possible.");
        using var content = new MemoryStream((int)entry.Length);
        CopyTo(entry, content, CancellationToken.None);
        return content.ToArray();
    }

    /// <summary>Writes the content of an entry.</summary>
    /// <param name="entry">The entry.</param>
    /// <param name="destination">Where to write it.</param>
    /// <param name="cancellationToken">Stops between two blocks.</param>
    /// <exception cref="InvalidDataException">The data is damaged, or has another length than the entry says.</exception>
    public void CopyTo(ArchiveEntry entry, Stream destination, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(destination);
        using var data = new FileSegmentStream(_file, entry.DataOffset, entry.CompressedLength);
        using Stream source = entry.IsCompressed ? new DeflateStream(data, CompressionMode.Decompress) : data;
        byte[] buffer = new byte[81920];
        long left = entry.Length;
        uint crc = 0xFFFFFFFF;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read;
            try
            {
                // One byte more than is left shows a content that is longer than it says.
                read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left + 1));
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' cannot be read: {exception.Message}", exception);
            }
            if (read == 0) break;
            if (read > left) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' has more content than the {entry.Length} bytes that it says.");
            crc = AppendToCrc32(crc, buffer.AsSpan(0, read));
            destination.Write(buffer, 0, read);
            left -= read;
        }
        if (left != 0) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' has less content than the {entry.Length} bytes that it says.");
        if (~crc != entry.Crc32) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' does not have the CRC-32 that it says: it is damaged.");
    }

    /// <summary>Adds a part of the file to a hash.</summary>
    /// <param name="hash">The hash.</param>
    /// <param name="offset">Where the part begins.</param>
    /// <param name="length">Its bytes. They are all inside the file.</param>
    public void AppendToHash(IncrementalHash hash, long offset, long length)
    {
        ArgumentNullException.ThrowIfNull(hash);
        byte[] buffer = new byte[81920];
        while (length > 0)
        {
            int read = RandomAccess.Read(_file, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length)), offset);
            if (read == 0) throw new InvalidDataException("The file has become shorter while it was read.");
            hash.AppendData(buffer, 0, read);
            offset += read;
            length -= read;
        }
    }

    private static ArchiveEntry ReadRecord(SafeFileHandle file, byte[] directory, ref int position, long centralDirectoryOffset)
    {
        int start = position;
        if (directory.Length - start < RecordHeaderLength || BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(start)) != RecordSignature) throw new InvalidDataException("Its central directory is damaged.");
        int host = directory[start + 5], flags = U16(directory, start + 8), method = U16(directory, start + 10);
        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(start + 16));
        long compressed = U32(directory, start + 20), length = U32(directory, start + 24);
        int nameLength = U16(directory, start + 28), extraLength = U16(directory, start + 30), commentLength = U16(directory, start + 32), disk = U16(directory, start + 34);
        uint attributes = BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(start + 38));
        long local = U32(directory, start + 42);
        int recordLength = RecordHeaderLength + nameLength + extraLength + commentLength;
        if (directory.Length - start < recordLength) throw new InvalidDataException("Its central directory is damaged.");
        position = start + recordLength;

        ReadOnlySpan<byte> rawName = directory.AsSpan(start + RecordHeaderLength, nameLength);
        string name = DecodeName(rawName, flags);
        string shown = PackageText.Show(name);
        if ((flags & (EncryptedFlag | StrongEncryptionFlag | MaskedHeadersFlag)) != 0) throw new InvalidDataException($"'{shown}' is encrypted.");
        if (method is not (Stored or Deflated)) throw new InvalidDataException($"'{shown}' is compressed with the method {method}. A package uses deflate or nothing.");
        if (method == Stored && compressed != length) throw new InvalidDataException($"'{shown}' is stored with two different lengths.");
        bool hasDescriptor = (flags & DescriptorFlag) != 0;
        if (method == Stored && hasDescriptor) throw new InvalidDataException($"'{shown}' is stored with its lengths after its data, where a reader of the stream cannot find its end.");
        if (disk != 0 || compressed == 0xFFFFFFFF || length == 0xFFFFFFFF || local == 0xFFFFFFFF) throw new InvalidDataException($"'{shown}' is a zip64 entry. A package has at most 10,000 files and 1 GiB.");
        CheckExtra(directory.AsSpan(start + RecordHeaderLength + nameLength, extraLength), shown);
        if (host is UnixHost or MacHost)
        {
            int type = (int)(attributes >> 16) & TypeMask;
            if (type != 0 && type != (name.EndsWith('/') ? FolderType : RegularType)) throw new InvalidDataException($"'{shown}' is a link or a special file. A package only has files and folders.");
        }
        // An empty deflate stream has 2 bytes.
        if (name.EndsWith('/') && (length != 0 || compressed > (method == Deflated ? 2 : 0))) throw new InvalidDataException($"The folder '{shown}' has a content.");

        // The local header has to say the same, because another reader would take its values.
        if (local > centralDirectoryOffset - LocalHeaderLength) throw new InvalidDataException($"'{shown}' begins outside of the data of the file.");
        byte[] header = new byte[LocalHeaderLength + nameLength];
        ReadExactly(file, header, local);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != LocalSignature || U16(header, 6) != flags || U16(header, 8) != method || U16(header, 26) != nameLength
            || !header.AsSpan(LocalHeaderLength).SequenceEqual(rawName)
            || !IsLocalValue(BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14)), crc, hasDescriptor) || !IsLocalValue(U32(header, 18), compressed, hasDescriptor)
            || !IsLocalValue(U32(header, 22), length, hasDescriptor))
            throw new InvalidDataException($"The local header of '{shown}' does not match its central record.");
        long data = local + LocalHeaderLength + nameLength;
        int localExtraLength = U16(header, 28);
        if (data + localExtraLength > centralDirectoryOffset) throw new InvalidDataException($"The local header of '{shown}' goes beyond the data of the file.");
        byte[] localExtra = new byte[localExtraLength];
        ReadExactly(file, localExtra, data);
        CheckExtra(localExtra, shown);
        data += localExtraLength;
        long end = data + compressed;
        if (end > centralDirectoryOffset) throw new InvalidDataException($"The data of '{shown}' goes beyond the data of the file.");
        if (hasDescriptor) end += ReadDescriptor(file, end, centralDirectoryOffset, crc, compressed, length, shown);
        return new ArchiveEntry(name, method == Deflated, hasDescriptor, compressed, length, crc, local, data, end, start, recordLength);
    }

    /// <summary>Finds out whether a value of the local header fits the central record. With a descriptor, a writer of a stream leaves it 0.</summary>
    private static bool IsLocalValue(long value, long central, bool hasDescriptor) => value == central || (hasDescriptor && value == 0);

    /// <summary>Reads the descriptor after the data of an entry, with or without its signature, and checks that it says what the central record says.</summary>
    /// <returns>Its bytes.</returns>
    private static int ReadDescriptor(SafeFileHandle file, long offset, long centralDirectoryOffset, uint crc, long compressed, long length, string shown)
    {
        Span<byte> descriptor = stackalloc byte[16];
        descriptor = descriptor[..(int)Math.Min(descriptor.Length, centralDirectoryOffset - offset)];
        ReadExactly(file, descriptor, offset);
        if (Matches(descriptor, 4)) return 16;
        if (Matches(descriptor, 0)) return 12;
        throw new InvalidDataException($"The descriptor of '{shown}' does not match its central record.");

        bool Matches(ReadOnlySpan<byte> bytes, int start) => bytes.Length >= start + 12 && (start == 0 || BinaryPrimitives.ReadUInt32LittleEndian(bytes) == DescriptorSignature)
            && BinaryPrimitives.ReadUInt32LittleEndian(bytes[start..]) == crc && U32(bytes, start + 4) == compressed && U32(bytes, start + 8) == length;
    }

    private static string DecodeName(ReadOnlySpan<byte> raw, int flags)
    {
        if (raw.Length == 0) throw new InvalidDataException("An entry has no name.");
        if (raw.Length > MaxNameLength) throw new InvalidDataException($"An entry has a name of {raw.Length} bytes, and at most {MaxNameLength} are possible.");
        string text;
        if ((flags & Utf8Flag) != 0)
        {
            try
            {
                text = s_utf8.GetString(raw);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("An entry has a name that is not UTF-8.");
            }
        }
        else
        {
            if (raw.ContainsAnyExceptInRange((byte)0, (byte)0x7F)) throw new InvalidDataException("An entry has a name with letters that are neither ASCII nor marked as UTF-8.");
            text = Encoding.ASCII.GetString(raw);
        }

        // The name is the path of the file as it is: 'dotnet pack' does not escape it, so '%41' is not an 'A'.
        string name = text;
        string shown = PackageText.Show(name);
        if (name.Any(static c => char.IsControl(c) || c == '\uFFFD')) throw new InvalidDataException($"The name '{shown}' has a control character.");
        if (name.Contains('\\')) throw new InvalidDataException($"The name '{shown}' has a backslash.");
        if (name.StartsWith('/')) throw new InvalidDataException($"The name '{shown}' is an absolute path.");
        if (Encoding.UTF8.GetByteCount(name) > MaxNameLength) throw new InvalidDataException($"The name '{shown}' has more than {MaxNameLength} bytes.");
        string[] parts = (name.EndsWith('/') ? name[..^1] : name).Split('/');
        foreach (string part in parts)
        {
            if (part is "" or "." or "..") throw new InvalidDataException($"The name '{shown}' has an empty part, '.' or '..'.");
            if (Encoding.UTF8.GetByteCount(part) > MaxNamePartLength) throw new InvalidDataException($"The name '{shown}' has a part with more than {MaxNamePartLength} bytes.");
        }
        return name;
    }

    /// <summary>Refuses two entries with one name, also when only the case differs, and a file with the name of a folder.</summary>
    private static void CheckNames(ArchiveEntry[] entries)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (ArchiveEntry entry in entries)
        {
            string name = entry.IsFolder ? entry.Name[..^1] : entry.Name;
            if (!names.Add(name)) throw new InvalidDataException($"The name '{PackageText.Show(name)}' is there twice.");
            for (int slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1)) folders.Add(name[..slash]);
        }
        foreach (ArchiveEntry entry in entries)
        {
            if (!entry.IsFolder && folders.Contains(entry.Name)) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' is a file and a folder.");
        }
    }

    /// <summary>
    /// Refuses entries that share bytes, and bytes that belong to no entry: the same content could be read in two ways, and a reader of the stream would find an entry that the central directory
    /// does not have.
    /// </summary>
    private static void CheckPlaces(ArchiveEntry[] entries, long centralDirectoryOffset)
    {
        ArchiveEntry[] sorted = [.. entries.OrderBy(static entry => entry.LocalHeaderOffset)];
        long expected = 0;
        string? previous = null;
        foreach (ArchiveEntry entry in sorted)
        {
            if (entry.LocalHeaderOffset < expected) throw new InvalidDataException($"'{PackageText.Show(previous)}' shares bytes with another entry.");
            if (entry.LocalHeaderOffset > expected) throw NotPlaced(previous);
            expected = entry.End;
            previous = entry.Name;
        }
        if (expected != centralDirectoryOffset) throw NotPlaced(previous);

        static InvalidDataException NotPlaced(string? previous) => new(previous is null
            ? "It has bytes before its first entry, which belong to no entry."
            : $"'{PackageText.Show(previous)}' is followed by bytes that belong to no entry.");
    }

    /// <summary>Checks an extra field. A zip64 field would give other lengths, and a field with a second name would give another name to other readers.</summary>
    private static void CheckExtra(ReadOnlySpan<byte> extra, string shown)
    {
        while (extra.Length >= 4)
        {
            int id = BinaryPrimitives.ReadUInt16LittleEndian(extra), size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (id == Zip64Field) throw new InvalidDataException($"'{shown}' is a zip64 entry. A package has at most 10,000 files and 1 GiB.");
            if (id == UnicodePathField) throw new InvalidDataException($"'{shown}' has a second name in an extra field.");
            if (extra.Length - 4 < size) throw new InvalidDataException($"'{shown}' has a damaged extra field.");
            extra = extra[(4 + size)..];
        }
        if (extra.Length != 0) throw new InvalidDataException($"'{shown}' has a damaged extra field.");
    }

    private static uint AppendToCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte value in data) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> buffer, long offset)
    {
        while (buffer.Length > 0)
        {
            int read = RandomAccess.Read(file, buffer, offset);
            if (read == 0) throw new InvalidDataException("The file has become shorter while it was read.");
            buffer = buffer[read..];
            offset += read;
        }
    }

    private static int U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);

    private static long U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);

    /// <summary>A part of a file, read with its own position.</summary>
    private sealed class FileSegmentStream(SafeFileHandle file, long offset, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, length - _position);
            if (count <= 0) return 0;
            int read = RandomAccess.Read(file, buffer[..count], offset + _position);
            if (read == 0) throw new InvalidDataException("The file has become shorter while it was read.");
            _position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
