using System.Text;
using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>
/// Owned handle to an open Linux DRM primary node with explicit master-lease management and capability negotiation.
/// Releases DRM master cleanly before closing its FD so replacement OS generations can acquire display ownership.
/// </summary>
public sealed class DrmDevice : IDisposable
{
    private readonly OwnedFd _fd;
    private bool _ownsMaster;
    private bool _disposed;

    private DrmDevice(
        OwnedFd fd,
        DrmNodeInfo nodeInfo,
        bool hasUniversalPlanes,
        bool hasAtomic,
        bool ownsMaster)
    {
        _fd = fd;
        NodeInfo = nodeInfo;
        HasUniversalPlanes = hasUniversalPlanes;
        HasAtomicModeset = hasAtomic;
        _ownsMaster = ownsMaster;
    }

    /// <summary>Gets metadata for the opened DRM node.</summary>
    public DrmNodeInfo NodeInfo { get; }

    /// <summary>Gets whether <c>DRM_CLIENT_CAP_UNIVERSAL_PLANES</c> was successfully enabled.</summary>
    public bool HasUniversalPlanes { get; }

    /// <summary>Gets whether <c>DRM_CLIENT_CAP_ATOMIC</c> was successfully enabled.</summary>
    public bool HasAtomicModeset { get; }

    /// <summary>Gets whether this handle currently holds DRM master authority.</summary>
    public bool OwnsMaster => _ownsMaster && !_disposed;

    /// <summary>
    /// Discovers the best KMS-capable DRM primary node and opens it.
    /// </summary>
    /// <param name="preferredNodePath">Optional explicit node path (for example <c>"/dev/dri/card1"</c>).</param>
    /// <param name="requireMaster">When <see langword="true"/>, ensures DRM master authority is held before returning.</param>
    /// <returns>An open <see cref="DrmDevice"/>.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown on non-Linux platforms.</exception>
    /// <exception cref="InvalidOperationException">Thrown when no usable DRM primary node is found or cannot be opened.</exception>
    public static DrmDevice OpenBest(string? preferredNodePath = null, bool requireMaster = true)
    {
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("DRM/KMS devices are only supported on Linux.");
        }

        var nodes = DrmNodeDiscovery.DiscoverNodes();
        var selected = DrmNodeDiscovery.SelectBestPrimaryNode(nodes, preferredNodePath);
        if (selected is null)
        {
            throw new InvalidOperationException(
                preferredNodePath is not null
                    ? $"Requested DRM primary node '{preferredNodePath}' was not found."
                    : "No KMS-capable DRM primary node was discovered under /sys/class/drm.");
        }

        return Open(selected, requireMaster);
    }

    /// <summary>
    /// Opens a specific discovered DRM node, negotiates universal-plane and atomic client capabilities,
    /// and verifies DRM master authority.
    /// </summary>
    /// <param name="nodeInfo">The discovered DRM node descriptor.</param>
    /// <param name="requireMaster">When <see langword="true"/>, attempts <c>drmSetMaster</c> if not already master.</param>
    /// <returns>An open <see cref="DrmDevice"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="nodeInfo"/> is <see langword="null"/>.</exception>
    /// <exception cref="PlatformNotSupportedException">Thrown on non-Linux platforms.</exception>
    /// <exception cref="InvalidOperationException">Thrown when opening the node or acquiring master fails.</exception>
    public static DrmDevice Open(DrmNodeInfo nodeInfo, bool requireMaster = true)
    {
        ArgumentNullException.ThrowIfNull(nodeInfo);
        if (nodeInfo.Kind != DrmNodeKind.Primary)
        {
            throw new ArgumentException("Modesetting requires a DRM primary node.", nameof(nodeInfo));
        }
        if (!OperatingSystem.IsLinux())
        {
            throw new PlatformNotSupportedException("DRM/KMS devices are only supported on Linux.");
        }

        byte[] pathBytes = Encoding.UTF8.GetBytes(nodeInfo.DevicePath);
        var openHow = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, pathBytes, in openHow);
        if (openRes.IsError)
        {
            throw new InvalidOperationException($"Failed to open DRM device '{nodeInfo.DevicePath}': {openRes.Error}.");
        }

        var ownedFd = openRes.Value;
        try
        {
            using var lease = ownedFd.Borrow();

            bool isMaster = libdrm.drmIsMaster(lease.RawFd) > 0;
            if (!isMaster && requireMaster)
            {
                int setRc = libdrm.drmSetMaster(lease.RawFd);
                isMaster = setRc == 0 || libdrm.drmIsMaster(lease.RawFd) > 0;
                if (!isMaster)
                {
                    throw new InvalidOperationException(
                        $"Failed to acquire DRM master on '{nodeInfo.DevicePath}' (drmSetMaster rc={setRc}).");
                }
            }

            bool universalPlanes = libdrm.drmSetClientCap(lease.RawFd, libdrm.DRM_CLIENT_CAP_UNIVERSAL_PLANES, 1) == 0;
            bool atomic = universalPlanes &&
                          libdrm.drmSetClientCap(lease.RawFd, libdrm.DRM_CLIENT_CAP_ATOMIC, 1) == 0;

            // Refresh live capability flags directly from the opened FD.
            var dumbCap = DrmIoctl.GetCapability(lease.Fd, DrmCapability.DumbBuffer);
            var primeCap = DrmIoctl.GetCapability(lease.Fd, DrmCapability.Prime);
            bool isKms = libdrm.drmIsKMS(lease.RawFd) > 0;
            if (!isKms)
            {
                throw new InvalidOperationException($"DRM node '{nodeInfo.DevicePath}' does not support KMS.");
            }

            var refreshedInfo = nodeInfo with
            {
                SupportsKms = isKms,
                SupportsDumbBuffer = dumbCap.IsSuccess && dumbCap.Value != 0,
                SupportsPrime = primeCap.IsSuccess && primeCap.Value != 0,
            };

            return new DrmDevice(ownedFd, refreshedInfo, universalPlanes, atomic, isMaster);
        }
        catch
        {
            ownedFd.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Borrows a scoped <see cref="FdLease"/> for syscall and libdrm operations on this DRM device.
    /// </summary>
    /// <returns>An active <see cref="FdLease"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the device has been disposed.</exception>
    public FdLease BorrowFd()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _fd.Borrow();
    }

    /// <summary>
    /// Attempts to borrow a scoped <see cref="FdLease"/> without throwing if the device is already disposed.
    /// </summary>
    /// <param name="lease">Receives the lease on success.</param>
    /// <returns><see langword="true"/> if a lease was acquired; otherwise <see langword="false"/>.</returns>
    public bool TryBorrowFd(out FdLease lease)
    {
        if (_disposed)
        {
            lease = default;
            return false;
        }

        return _fd.TryBorrow(out lease);
    }

    /// <summary>
    /// Explicitly drops DRM master authority so another process or Melody OS generation can take over display ownership.
    /// </summary>
    /// <exception cref="InvalidOperationException">The kernel refused to drop master; ownership is retained.</exception>
    public void DropMaster()
    {
        if (!_ownsMaster || _disposed)
        {
            return;
        }

        if (_fd.TryBorrow(out var lease))
        {
            using (lease)
            {
                int rc = libdrm.drmDropMaster(lease.RawFd);
                if (rc != 0)
                {
                    throw new InvalidOperationException($"drmDropMaster failed (rc={rc}).");
                }
                _ownsMaster = false;
            }
        }
    }

    /// <summary>
    /// Drops DRM master (if held) and closes the underlying DRM device file descriptor.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            DropMaster();
        }
        finally
        {
            _disposed = true;
            _ownsMaster = false;
            _fd.Dispose();
        }
    }
}
