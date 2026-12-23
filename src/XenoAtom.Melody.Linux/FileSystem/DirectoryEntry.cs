using System.Buffers.Binary;

namespace XenoAtom.Melody.Linux.FileSystem;

/// <summary>
/// File type indicator reported in Linux <c>linux_dirent64.d_type</c>.
/// </summary>
public enum LinuxDirEntryType : byte
{
    /// <summary>Unknown file type (<c>DT_UNKNOWN</c>).</summary>
    Unknown = 0,
    /// <summary>Named pipe / FIFO (<c>DT_FIFO</c>).</summary>
    Fifo = 1,
    /// <summary>Character device (<c>DT_CHR</c>).</summary>
    CharDevice = 2,
    /// <summary>Directory (<c>DT_DIR</c>).</summary>
    Directory = 4,
    /// <summary>Block device (<c>DT_BLK</c>).</summary>
    BlockDevice = 6,
    /// <summary>Regular file (<c>DT_REG</c>).</summary>
    RegularFile = 8,
    /// <summary>Symbolic link (<c>DT_LNK</c>).</summary>
    Symlink = 10,
    /// <summary>Unix domain socket (<c>DT_SOCK</c>).</summary>
    Socket = 12,
    /// <summary>Whiteout entry (<c>DT_WHT</c>).</summary>
    Whiteout = 14,
}

/// <summary>
/// Zero-allocation view of a single directory entry decoded from a <c>getdents64(2)</c> buffer.
/// </summary>
public readonly ref struct LinuxDirectoryEntry
{
    /// <summary>
    /// Initializes a new <see cref="LinuxDirectoryEntry"/>.
    /// </summary>
    public LinuxDirectoryEntry(ulong inode, long offset, LinuxDirEntryType type, ReadOnlySpan<byte> name)
    {
        Inode = inode;
        Offset = offset;
        Type = type;
        Name = name;
    }

    /// <summary>Gets the 64-bit inode number (<c>d_ino</c>).</summary>
    public ulong Inode { get; }

    /// <summary>Gets the filesystem-specific directory offset cookie (<c>d_off</c>).</summary>
    public long Offset { get; }

    /// <summary>Gets the entry type (<c>d_type</c>).</summary>
    public LinuxDirEntryType Type { get; }

    /// <summary>Gets the UTF-8 entry name without trailing NUL bytes.</summary>
    public ReadOnlySpan<byte> Name { get; }

    /// <summary>Gets a value indicating whether this entry is <c>"."</c> or <c>".."</c>.</summary>
    public bool IsDotOrDotDot =>
        (Name.Length == 1 && Name[0] == (byte)'.') ||
        (Name.Length == 2 && Name[0] == (byte)'.' && Name[1] == (byte)'.');
}

/// <summary>
/// Zero-allocation span enumerator for Linux <c>getdents64(2)</c> (<c>struct linux_dirent64</c>) buffers.
/// </summary>
public ref struct GetDents64Enumerator
{
    /// <summary>
    /// Fixed header size of <c>struct linux_dirent64</c> before <c>d_name</c> (8 + 8 + 2 + 1 = 19 bytes).
    /// </summary>
    public const int HeaderSize = 19;

    private readonly ReadOnlySpan<byte> _buffer;
    private int _position;
    private LinuxDirectoryEntry _current;
    private bool _malformed;

    /// <summary>
    /// Initializes a new <see cref="GetDents64Enumerator"/> over the bytes populated by <c>getdents64(2)</c>.
    /// </summary>
    /// <param name="buffer">The slice of bytes returned by <see cref="LinuxFs.GetDents64"/>.</param>
    public GetDents64Enumerator(ReadOnlySpan<byte> buffer)
    {
        _buffer = buffer;
        _position = 0;
        _current = default;
        _malformed = false;
    }

    /// <summary>
    /// Gets the current directory entry.
    /// </summary>
    public readonly LinuxDirectoryEntry Current => _current;

    /// <summary>
    /// Gets a value indicating whether parsing stopped due to a malformed or truncated <c>linux_dirent64</c> record.
    /// </summary>
    public readonly bool IsMalformed => _malformed;

    /// <summary>
    /// Enables <c>foreach</c> enumeration directly on this enumerator.
    /// </summary>
    public readonly GetDents64Enumerator GetEnumerator() => this;

    /// <summary>
    /// Advances to the next <c>linux_dirent64</c> record in the buffer.
    /// </summary>
    /// <returns><see langword="true"/> if another valid entry was decoded; otherwise <see langword="false"/>.</returns>
    public bool MoveNext()
    {
        if (_malformed || _position >= _buffer.Length)
        {
            return false;
        }

        int remaining = _buffer.Length - _position;
        if (remaining < HeaderSize + 1)
        {
            _malformed = true;
            return false;
        }

        ReadOnlySpan<byte> record = _buffer.Slice(_position);
        ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(0, 8));
        long off = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(8, 8));
        ushort reclen = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(16, 2));
        var type = (LinuxDirEntryType)record[18];

        if (reclen < HeaderSize + 1 || reclen > remaining)
        {
            _malformed = true;
            return false;
        }

        ReadOnlySpan<byte> rawName = record.Slice(HeaderSize, reclen - HeaderSize);
        int nulIndex = rawName.IndexOf((byte)0);
        if (nulIndex < 0)
        {
            _malformed = true;
            return false;
        }

        _current = new LinuxDirectoryEntry(ino, off, type, rawName.Slice(0, nulIndex));
        _position += reclen;
        return true;
    }
}
