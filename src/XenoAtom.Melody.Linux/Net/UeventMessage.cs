using System.Globalization;
using System.Text;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Parsed Linux kernel hotplug uevent message received from a <c>NETLINK_KOBJECT_UEVENT</c> socket.
/// </summary>
public sealed class UeventMessage
{
    private readonly Dictionary<string, string> _properties;

    private UeventMessage(
        string? header,
        string? action,
        string? devPath,
        string? subsystem,
        string? devName,
        string? modalias,
        int? major,
        int? minor,
        ulong? seqNum,
        Dictionary<string, string> properties)
    {
        Header = header;
        Action = action;
        DevPath = devPath;
        Subsystem = subsystem;
        DevName = devName;
        Modalias = modalias;
        Major = major;
        Minor = minor;
        SeqNum = seqNum;
        _properties = properties;
    }

    /// <summary>Gets the optional leading header string (for example <c>add@/devices/...</c>).</summary>
    public string? Header { get; }

    /// <summary>Gets the uevent <c>ACTION</c> property (for example <c>add</c>, <c>remove</c>, <c>change</c>).</summary>
    public string? Action { get; }

    /// <summary>Gets the kernel sysfs <c>DEVPATH</c> property.</summary>
    public string? DevPath { get; }

    /// <summary>Gets the kernel <c>SUBSYSTEM</c> property (for example <c>drm</c>, <c>input</c>, <c>block</c>).</summary>
    public string? Subsystem { get; }

    /// <summary>Gets the device node path relative to <c>/dev</c> (<c>DEVNAME</c>), if present.</summary>
    public string? DevName { get; }

    /// <summary>Gets the kernel hardware modalias (<c>MODALIAS</c>) used for automatic module loading, if present.</summary>
    public string? Modalias { get; }

    /// <summary>Gets the device major number (<c>MAJOR</c>), if present and valid.</summary>
    public int? Major { get; }

    /// <summary>Gets the device minor number (<c>MINOR</c>), if present and valid.</summary>
    public int? Minor { get; }

    /// <summary>Gets the monotonic uevent sequence number (<c>SEQNUM</c>), if present and valid.</summary>
    public ulong? SeqNum { get; }

    /// <summary>Gets all parsed <c>KEY=VALUE</c> properties.</summary>
    public IReadOnlyDictionary<string, string> Properties => _properties;

    /// <summary>
    /// Parses a NUL-delimited kernel <c>NETLINK_KOBJECT_UEVENT</c> datagram payload.
    /// Rejects libudev binary-prefixed packets (<c>libudev\0</c>) and malformed empty frames.
    /// </summary>
    /// <param name="payload">Raw bytes received from a <c>NETLINK_KOBJECT_UEVENT</c> socket.</param>
    /// <param name="message">When this method returns <see langword="true"/>, receives the parsed <see cref="UeventMessage"/>.</param>
    /// <returns><see langword="true"/> if a valid uevent message was parsed; otherwise <see langword="false"/>.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, out UeventMessage? message)
    {
        message = null;
        if (payload.IsEmpty || payload[^1] != 0)
        {
            return false;
        }

        // Reject libudev binary-header monitor packets ("libudev\0").
        if (payload.Length >= 8 && payload.Slice(0, 8).SequenceEqual("libudev\0"u8))
        {
            return false;
        }

        string? header = null;
        string? action = null;
        string? devPath = null;
        string? subsystem = null;
        string? devName = null;
        string? modalias = null;
        int? major = null;
        int? minor = null;
        ulong? seqNum = null;
        var props = new Dictionary<string, string>(StringComparer.Ordinal);

        int offset = 0;
        bool firstToken = true;

        while (offset < payload.Length)
        {
            int nulOffset = payload.Slice(offset).IndexOf((byte)0);
            ReadOnlySpan<byte> token = nulOffset >= 0
                ? payload.Slice(offset, nulOffset)
                : payload.Slice(offset);

            offset = nulOffset >= 0 ? offset + nulOffset + 1 : payload.Length;

            if (token.IsEmpty)
            {
                firstToken = false;
                continue;
            }

            int eq = token.IndexOf((byte)'=');
            if (eq < 0)
            {
                if (firstToken && token.IndexOf((byte)'@') > 0)
                {
                    header = Encoding.UTF8.GetString(token);
                }

                firstToken = false;
                continue;
            }

            firstToken = false;
            if (eq == 0)
            {
                continue;
            }

            string key = Encoding.UTF8.GetString(token.Slice(0, eq));
            string value = Encoding.UTF8.GetString(token.Slice(eq + 1));
            if (!props.TryAdd(key, value)) return false;

            switch (key)
            {
                case "ACTION":
                    action = value;
                    break;
                case "DEVPATH":
                    devPath = value;
                    break;
                case "SUBSYSTEM":
                    subsystem = value;
                    break;
                case "DEVNAME":
                    devName = value;
                    break;
                case "MODALIAS":
                    modalias = value;
                    break;
                case "MAJOR":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int maj)) return false;
                    major = maj;
                    break;
                case "MINOR":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int min)) return false;
                    minor = min;
                    break;
                case "SEQNUM":
                    if (!ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seq)) return false;
                    seqNum = seq;
                    break;
            }
        }

        if (props.Count == 0)
        {
            return false;
        }

        message = new UeventMessage(header, action, devPath, subsystem, devName, modalias, major, minor, seqNum, props);
        return true;
    }
}
