using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>
/// Kind of Linux DRM character device node under <c>/dev/dri</c>.
/// </summary>
public enum DrmNodeKind
{
    /// <summary>Primary display/modesetting node (<c>/dev/dri/card*</c>).</summary>
    Primary,

    /// <summary>Unprivileged GPU render node (<c>/dev/dri/renderD*</c>).</summary>
    Render,
}

/// <summary>
/// Raw sysfs snapshot describing one DRM node directory under <c>/sys/class/drm</c>.
/// Used to separate pure discovery/ranking logic from live filesystem I/O for deterministic unit testing.
/// </summary>
/// <param name="NodeName">Entry name such as <c>"card0"</c> or <c>"renderD128"</c>.</param>
/// <param name="DevPath">Resolved device node path such as <c>"/dev/dri/card0"</c>.</param>
/// <param name="DevMajorMinor">Contents of <c>dev</c> file formatted as <c>"major:minor"</c>.</param>
/// <param name="DriverName">Name of the DRM driver, or of the driver in <c>device/uevent</c> when the node cannot be opened.</param>
/// <param name="PhysicalDeviceKey">Canonical sysfs path or identifier of the backing hardware device used to pair primary and render nodes.</param>
/// <param name="IsBootVga">Whether <c>device/boot_vga</c> equals <c>1</c>.</param>
/// <param name="SupportsKms">Whether the node supports KMS modesetting (probed via <c>drmIsKMS</c>).</param>
/// <param name="SupportsDumbBuffer">Whether <c>DRM_CAP_DUMB_BUFFER</c> is supported.</param>
/// <param name="SupportsPrime">Whether <c>DRM_CAP_PRIME</c> import/export is supported.</param>
public sealed record DrmSysfsEntry(
    string NodeName,
    string DevPath,
    string? DevMajorMinor,
    string? DriverName,
    string? PhysicalDeviceKey,
    bool IsBootVga,
    bool SupportsKms = true,
    bool SupportsDumbBuffer = true,
    bool SupportsPrime = false);

/// <summary>
/// Discovered Linux DRM device node metadata.
/// </summary>
/// <param name="Name">Sysfs node name (for example <c>"card0"</c> or <c>"renderD128"</c>).</param>
/// <param name="DevicePath">Character device path under <c>/dev/dri</c>.</param>
/// <param name="Kind">Whether this is a primary modesetting node or a render node.</param>
/// <param name="DevMajor">Character device major number.</param>
/// <param name="DevMinor">Character device minor number.</param>
/// <param name="DriverName">Kernel DRM driver name (for example <c>"virtio_gpu"</c>, <c>"i915"</c>, <c>"simpledrm"</c>).</param>
/// <param name="IsBootVga">Whether firmware marked the parent PCI/platform device as boot VGA.</param>
/// <param name="SupportsKms">Whether KMS modesetting is supported on this node.</param>
/// <param name="SupportsDumbBuffer">Whether dumb scanout buffers (<c>DRM_CAP_DUMB_BUFFER</c>) are supported.</param>
/// <param name="SupportsPrime">Whether PRIME <c>dma-buf</c> sharing (<c>DRM_CAP_PRIME</c>) is supported.</param>
/// <param name="PairedRenderNodePath">Associated render node path sharing the same backing device, if any.</param>
/// <param name="PairedRenderMajor">Major number of the associated render node, if any.</param>
/// <param name="PairedRenderMinor">Minor number of the associated render node, if any.</param>
public sealed record DrmNodeInfo(
    string Name,
    string DevicePath,
    DrmNodeKind Kind,
    int DevMajor,
    int DevMinor,
    string DriverName,
    bool IsBootVga,
    bool SupportsKms,
    bool SupportsDumbBuffer,
    bool SupportsPrime,
    string? PairedRenderNodePath = null,
    int? PairedRenderMajor = null,
    int? PairedRenderMinor = null);

/// <summary>
/// Discovers and ranks Linux DRM primary and render nodes via <c>/sys/class/drm</c> and DRM capability ioctls
/// without ever hardcoding <c>/dev/dri/card0</c>.
/// </summary>
public static class DrmNodeDiscovery
{
    /// <summary>Default sysfs DRM class directory.</summary>
    public const string DefaultSysfsDrmRoot = "/sys/class/drm";

    /// <summary>Default device node directory.</summary>
    public const string DefaultDevDriRoot = "/dev/dri";

    /// <summary>
    /// Parses a <c>"major:minor"</c> sysfs <c>dev</c> file value.
    /// </summary>
    /// <param name="text">Raw sysfs text.</param>
    /// <param name="major">Receives the parsed device major number.</param>
    /// <param name="minor">Receives the parsed device minor number.</param>
    /// <returns><see langword="true"/> if parsed successfully; otherwise <see langword="false"/>.</returns>
    public static bool TryParseMajorMinor(ReadOnlySpan<char> text, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        text = text.Trim();
        int colon = text.IndexOf(':');
        if (colon <= 0 || colon >= text.Length - 1)
        {
            return false;
        }

        return int.TryParse(text.Slice(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(text.Slice(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }

    /// <summary>
    /// Extracts the kernel driver name from a sysfs <c>device/uevent</c> payload (<c>DRIVER=&lt;name&gt;</c>).
    /// </summary>
    /// <param name="ueventText">Contents of a <c>uevent</c> file.</param>
    /// <returns>The parsed driver name, or <see langword="null"/> if not present.</returns>
    public static string? ParseDriverFromUevent(ReadOnlySpan<char> ueventText)
    {
        while (!ueventText.IsEmpty)
        {
            int nl = ueventText.IndexOf('\n');
            ReadOnlySpan<char> line = nl >= 0 ? ueventText.Slice(0, nl) : ueventText;
            ueventText = nl >= 0 ? ueventText.Slice(nl + 1) : ReadOnlySpan<char>.Empty;

            line = line.Trim();
            const string Prefix = "DRIVER=";
            if (line.StartsWith(Prefix, StringComparison.Ordinal) && line.Length > Prefix.Length)
            {
                return line.Slice(Prefix.Length).ToString();
            }
        }

        return null;
    }

    /// <summary>
    /// Classifies a <c>/sys/class/drm</c> entry name as a primary node (<c>card&lt;N&gt;</c>), render node (<c>renderD&lt;N&gt;</c>),
    /// or non-node entry (such as connector directories <c>card0-Virtual-1</c>).
    /// </summary>
    /// <param name="entryName">The sysfs directory entry name.</param>
    /// <param name="kind">Receives the classified <see cref="DrmNodeKind"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="entryName"/> is a DRM primary or render node; otherwise <see langword="false"/>.</returns>
    public static bool TryClassifyNodeName(ReadOnlySpan<char> entryName, out DrmNodeKind kind)
    {
        kind = default;
        if (entryName.StartsWith("card", StringComparison.Ordinal) && entryName.Length > 4)
        {
            var suffix = entryName.Slice(4);
            if (IsAllAsciiDigits(suffix))
            {
                kind = DrmNodeKind.Primary;
                return true;
            }
        }
        else if (entryName.StartsWith("renderD", StringComparison.Ordinal) && entryName.Length > 7)
        {
            var suffix = entryName.Slice(7);
            if (IsAllAsciiDigits(suffix))
            {
                kind = DrmNodeKind.Render;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Converts raw sysfs entries into paired, deterministically ranked <see cref="DrmNodeInfo"/> records.
    /// </summary>
    /// <param name="entries">Raw sysfs entries.</param>
    /// <returns>Ranked DRM nodes (primary KMS-capable non-simpledrm boot devices first, then fallbacks, then render nodes).</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="entries"/> is <see langword="null"/>.</exception>
    public static IReadOnlyList<DrmNodeInfo> ParseSysfsSnapshot(IReadOnlyList<DrmSysfsEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var renderByDevice = new Dictionary<string, (string Path, int Major, int Minor)>(StringComparer.Ordinal);
        var parsed = new List<(DrmNodeInfo Info, string? DeviceKey)>(entries.Count);

        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.NodeName) ||
                !TryClassifyNodeName(entry.NodeName.AsSpan(), out var kind))
            {
                continue;
            }

            if (entry.DevMajorMinor is null || !TryParseMajorMinor(entry.DevMajorMinor.AsSpan(), out int major, out int minor))
            {
                continue;
            }

            string driver = string.IsNullOrWhiteSpace(entry.DriverName) ? "unknown" : entry.DriverName.Trim();
            var info = new DrmNodeInfo(
                entry.NodeName,
                entry.DevPath,
                kind,
                major,
                minor,
                driver,
                entry.IsBootVga,
                entry.SupportsKms,
                entry.SupportsDumbBuffer,
                entry.SupportsPrime);

            parsed.Add((info, entry.PhysicalDeviceKey));

            if (kind == DrmNodeKind.Render && !string.IsNullOrEmpty(entry.PhysicalDeviceKey))
            {
                renderByDevice.TryAdd(entry.PhysicalDeviceKey, (entry.DevPath, major, minor));
            }
        }

        var result = new List<DrmNodeInfo>(parsed.Count);
        foreach (var (info, deviceKey) in parsed)
        {
            if (info.Kind == DrmNodeKind.Primary &&
                !string.IsNullOrEmpty(deviceKey) &&
                renderByDevice.TryGetValue(deviceKey, out var render))
            {
                result.Add(info with
                {
                    PairedRenderNodePath = render.Path,
                    PairedRenderMajor = render.Major,
                    PairedRenderMinor = render.Minor,
                });
            }
            else
            {
                result.Add(info);
            }
        }

        result.Sort(CompareNodes);
        return result;
    }

    /// <summary>
    /// Discovers DRM nodes from <paramref name="sysfsDrmRoot"/> and <paramref name="devDriRoot"/>.
    /// On Linux, optionally opens each primary node to probe KMS, dumb-buffer, and PRIME capabilities.
    /// </summary>
    /// <param name="sysfsDrmRoot">Path to <c>/sys/class/drm</c>.</param>
    /// <param name="devDriRoot">Path to <c>/dev/dri</c>.</param>
    /// <param name="probeCapabilities">When <see langword="true"/> on Linux, opens nodes to query DRM capability ioctls.</param>
    /// <returns>Ranked list of discovered DRM nodes.</returns>
    public static IReadOnlyList<DrmNodeInfo> DiscoverNodes(
        string sysfsDrmRoot = DefaultSysfsDrmRoot,
        string devDriRoot = DefaultDevDriRoot,
        bool probeCapabilities = true)
    {
        if (string.IsNullOrWhiteSpace(sysfsDrmRoot) || !Directory.Exists(sysfsDrmRoot))
        {
            return Array.Empty<DrmNodeInfo>();
        }

        var entries = new List<DrmSysfsEntry>();
        foreach (string dirPath in Directory.EnumerateDirectories(sysfsDrmRoot))
        {
            string nodeName = Path.GetFileName(dirPath);
            if (!TryClassifyNodeName(nodeName.AsSpan(), out var kind))
            {
                continue;
            }

            string? devText = TryReadAllText(Path.Combine(dirPath, "dev"));
            string deviceDir = Path.Combine(dirPath, "device");
            string? uevent = TryReadAllText(Path.Combine(deviceDir, "uevent"));
            string? driver = uevent is not null ? ParseDriverFromUevent(uevent.AsSpan()) : null;
            string? bootVgaText = TryReadAllText(Path.Combine(deviceDir, "boot_vga"));
            bool isBootVga = bootVgaText is not null && bootVgaText.Trim() == "1";

            string? physicalKey = ResolvePhysicalDeviceKey(deviceDir);
            string devPath = Path.Combine(devDriRoot, nodeName).Replace('\\', '/');

            bool supportsKms = kind == DrmNodeKind.Primary && (!probeCapabilities || !OperatingSystem.IsLinux());
            bool supportsDumb = supportsKms;
            bool supportsPrime = false;

            if (probeCapabilities && OperatingSystem.IsLinux() && File.Exists(devPath))
            {
                ProbeNodeCapabilities(devPath, kind, ref driver, ref supportsKms, ref supportsDumb, ref supportsPrime);
            }

            entries.Add(new DrmSysfsEntry(
                nodeName,
                devPath,
                devText,
                driver,
                physicalKey,
                isBootVga,
                supportsKms,
                supportsDumb,
                supportsPrime));
        }

        return ParseSysfsSnapshot(entries);
    }

    /// <summary>
    /// Selects the highest-priority primary KMS-capable node from <paramref name="nodes"/>,
    /// optionally matching an explicit <paramref name="preferredNodePath"/>.
    /// </summary>
    /// <param name="nodes">Discovered DRM nodes.</param>
    /// <param name="preferredNodePath">Optional explicit device path override.</param>
    /// <returns>The selected primary <see cref="DrmNodeInfo"/>, or <see langword="null"/> if none is suitable.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="nodes"/> is <see langword="null"/>.</exception>
    public static DrmNodeInfo? SelectBestPrimaryNode(IReadOnlyList<DrmNodeInfo> nodes, string? preferredNodePath = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        if (!string.IsNullOrWhiteSpace(preferredNodePath))
        {
            foreach (var node in nodes)
            {
                if (node.Kind == DrmNodeKind.Primary &&
                    string.Equals(node.DevicePath, preferredNodePath, StringComparison.Ordinal))
                {
                    return node;
                }
            }

            return null;
        }

        DrmNodeInfo? best = null;
        foreach (var node in nodes)
        {
            if (node.Kind != DrmNodeKind.Primary || !node.SupportsKms)
            {
                continue;
            }

            if (best is null || CompareNodes(node, best) < 0)
            {
                best = node;
            }
        }

        return best;
    }

    private static int CompareNodes(DrmNodeInfo a, DrmNodeInfo b)
    {
        // Primary nodes before render nodes.
        int kindCmp = a.Kind.CompareTo(b.Kind);
        if (kindCmp != 0)
        {
            return kindCmp;
        }

        if (a.Kind == DrmNodeKind.Primary)
        {
            // KMS-capable before non-KMS.
            int kmsCmp = b.SupportsKms.CompareTo(a.SupportsKms);
            if (kmsCmp != 0)
            {
                return kmsCmp;
            }

            // Prefer real/virtual GPU drivers (virtio_gpu, i915, amdgpu, etc.) over those that only have the picture of the firmware.
            bool aSimple = IsFirmwareFallbackDriver(a.DriverName);
            bool bSimple = IsFirmwareFallbackDriver(b.DriverName);
            int driverCmp = aSimple.CompareTo(bSimple);
            if (driverCmp != 0)
            {
                return driverCmp;
            }

            // Prefer boot VGA device.
            int bootCmp = b.IsBootVga.CompareTo(a.IsBootVga);
            if (bootCmp != 0)
            {
                return bootCmp;
            }

            // Prefer nodes with dumb buffer support for cross-host baseline.
            int dumbCmp = b.SupportsDumbBuffer.CompareTo(a.SupportsDumbBuffer);
            if (dumbCmp != 0)
            {
                return dumbCmp;
            }
        }

        int minorCmp = a.DevMinor.CompareTo(b.DevMinor);
        return minorCmp != 0 ? minorCmp : string.CompareOrdinal(a.Name, b.Name);
    }

    private static bool IsFirmwareFallbackDriver(string driverName) => driverName is "simpledrm" or "efidrm" or "vesadrm" or "ofdrm";

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        foreach (char c in span)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryReadAllText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ResolvePhysicalDeviceKey(string deviceDir)
    {
        try
        {
            if (!Directory.Exists(deviceDir))
            {
                return null;
            }

            var info = new DirectoryInfo(deviceDir);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target?.FullName ?? info.FullName;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ProbeNodeCapabilities(
        string devPath,
        DrmNodeKind kind,
        ref string? driver,
        ref bool supportsKms,
        ref bool supportsDumb,
        ref bool supportsPrime)
    {
        // Failed probes must not advertise capabilities and outrank usable fallback nodes.
        supportsKms = false;
        supportsDumb = false;
        supportsPrime = false;
        byte[] pathBytes = Encoding.UTF8.GetBytes(devPath);
        var openHow = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, pathBytes, in openHow);
        if (openRes.IsError)
        {
            // Fallback to read-only probe if write access is restricted.
            openHow = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NonBlocking);
            openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, pathBytes, in openHow);
            if (openRes.IsError)
            {
                return;
            }
        }

        using var ownedFd = openRes.Value;
        using var lease = ownedFd.Borrow();

        // The driver in sysfs is the one of the bus, such as virtio-pci, and tells nothing about the card.
        if (DrmIoctl.GetDriverName(lease.Fd) is { IsSuccess: true, Value: { Length: > 0 } name })
        {
            driver = name;
        }

        if (kind == DrmNodeKind.Primary)
        {
            try
            {
                supportsKms = libdrm.drmIsKMS(lease.RawFd) > 0;
            }
            catch (DllNotFoundException)
            {
                // A missing library is not evidence that the node is KMS-capable.
            }
        }
        else
        {
            supportsKms = false;
        }

        var dumbCap = DrmIoctl.GetCapability(lease.Fd, DrmCapability.DumbBuffer);
        supportsDumb = dumbCap.IsSuccess && dumbCap.Value != 0;

        var primeCap = DrmIoctl.GetCapability(lease.Fd, DrmCapability.Prime);
        supportsPrime = primeCap.IsSuccess && primeCap.Value != 0;
    }
}
