// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;

namespace XenoAtom.Melody.Capabilities;

/// <summary>
/// Tracks mediated lease lifetime and generation binding for issued capabilities.
/// Brokered operations check <see cref="IsRevoked"/> before executing; strong revocation
/// of already-handed-out raw FDs also requires terminating the component process.
/// </summary>
public sealed class CapabilityLease
{
    private int _revoked;
    private long _revokedAtUtcTicks;

    /// <summary>
    /// Initializes a new active <see cref="CapabilityLease"/>.
    /// </summary>
    /// <param name="leaseId">Unique monotonic lease identifier assigned by the broker.</param>
    /// <param name="componentId">Supervised component identifier.</param>
    /// <param name="generationId">OS generation identifier bound to this lease.</param>
    /// <param name="processId">OS PID recorded at component launch (or 0 if pre-launch).</param>
    /// <param name="uid">Effective UID assigned to the component.</param>
    /// <param name="gid">Effective GID assigned to the component.</param>
    public CapabilityLease(ulong leaseId, string componentId, string generationId, int processId, uint uid, uint gid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        LeaseId = leaseId;
        ComponentId = componentId;
        GenerationId = generationId;
        ProcessId = processId;
        Uid = uid;
        Gid = gid;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>Gets the unique monotonic lease identifier.</summary>
    public ulong LeaseId { get; }

    /// <summary>Gets the supervised component identifier.</summary>
    public string ComponentId { get; }

    /// <summary>Gets the immutable OS generation identifier bound to this lease.</summary>
    public string GenerationId { get; }

    /// <summary>Gets the OS process ID bound at launch.</summary>
    public int ProcessId { get; }

    /// <summary>Gets the UID bound at launch.</summary>
    public uint Uid { get; }

    /// <summary>Gets the GID bound at launch.</summary>
    public uint Gid { get; }

    /// <summary>Gets the UTC creation timestamp.</summary>
    public DateTimeOffset CreatedAtUtc { get; }

    /// <summary>Gets a value indicating whether this lease has been revoked.</summary>
    public bool IsRevoked => Volatile.Read(ref _revoked) != 0;

    /// <summary>Gets the UTC timestamp when the lease was revoked, or <see langword="null"/> if still active.</summary>
    public DateTimeOffset? RevokedAtUtc
    {
        get
        {
            long ticks = Volatile.Read(ref _revokedAtUtcTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Marks this lease as revoked. Subsequent brokered capability operations will fail closed.
    /// </summary>
    /// <returns><see langword="true"/> if this call transitioned the lease to revoked; <see langword="false"/> if already revoked.</returns>
    public bool Revoke()
    {
        if (Interlocked.Exchange(ref _revoked, 1) != 0)
        {
            return false;
        }

        Volatile.Write(ref _revokedAtUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
        return true;
    }

    /// <summary>
    /// Throws <see cref="UnauthorizedAccessException"/> if this lease has been revoked.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Thrown when <see cref="IsRevoked"/> is <see langword="true"/>.</exception>
    public void ThrowIfRevoked()
    {
        if (IsRevoked)
        {
            throw new UnauthorizedAccessException(
                $"Capability lease {LeaseId} for component '{ComponentId}' (generation '{GenerationId}') has been revoked.");
        }
    }
}

/// <summary>
/// Mediated directory capability handle supporting explicit rights attenuation and Linux <c>openat2(2)</c>
/// confined path resolution (<c>RESOLVE_BENEATH | RESOLVE_NO_MAGICLINKS</c>).
/// </summary>
public sealed class DirectoryCapability : IDisposable
{
    private readonly OwnedFd? _dirFd;
    private readonly bool _ownsFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="DirectoryCapability"/>.
    /// </summary>
    /// <param name="name">Logical directory name.</param>
    /// <param name="hostPath">Supervisor-resolved host directory path.</param>
    /// <param name="rights">Effective granted rights.</param>
    /// <param name="lease">Mediating capability lease.</param>
    /// <param name="noSymlinks">Whether to enforce <c>RESOLVE_NO_SYMLINKS</c>.</param>
    /// <param name="noCrossMount">Whether to enforce <c>RESOLVE_NO_XDEV</c>.</param>
    /// <param name="dirFd">Optional Linux directory FD backing this capability.</param>
    /// <param name="ownsFd">Whether disposing this handle disposes <paramref name="dirFd"/>.</param>
    public DirectoryCapability(
        string name,
        string hostPath,
        DirectoryRights rights,
        CapabilityLease lease,
        bool noSymlinks = true,
        bool noCrossMount = true,
        OwnedFd? dirFd = null,
        bool ownsFd = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);
        ArgumentNullException.ThrowIfNull(lease);

        Name = name;
        HostPath = hostPath;
        Rights = rights;
        Lease = lease;
        NoSymlinks = noSymlinks;
        NoCrossMount = noCrossMount;
        _dirFd = dirFd;
        _ownsFd = ownsFd;
    }

    /// <summary>Gets the logical directory name.</summary>
    public string Name { get; }

    /// <summary>Gets the supervisor-resolved host directory path.</summary>
    public string HostPath { get; }

    /// <summary>Gets the effective directory access rights.</summary>
    public DirectoryRights Rights { get; }

    /// <summary>Gets the mediating <see cref="CapabilityLease"/>.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>Gets a value indicating whether symlink traversal is blocked.</summary>
    public bool NoSymlinks { get; }

    /// <summary>Gets a value indicating whether cross-mount traversal is blocked.</summary>
    public bool NoCrossMount { get; }

    /// <summary>Gets a value indicating whether a live Linux directory FD is attached.</summary>
    public bool HasKernelFd => _dirFd is not null && !_dirFd.IsInvalid && !_dirFd.IsClosed;

    /// <summary>
    /// Derives an attenuated <see cref="DirectoryCapability"/> whose rights are the strict intersection
    /// of <see cref="Rights"/> and <paramref name="requestedRights"/>. Rights can never be widened.
    /// </summary>
    /// <param name="requestedRights">The desired subset of rights.</param>
    /// <returns>A new attenuated <see cref="DirectoryCapability"/> sharing the same lease.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this capability is disposed.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown if the lease is revoked.</exception>
    public DirectoryCapability Attenuate(DirectoryRights requestedRights)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        return new DirectoryCapability(
            Name,
            HostPath,
            Rights & requestedRights,
            Lease,
            NoSymlinks,
            NoCrossMount,
            _dirFd,
            ownsFd: false);
    }

    /// <summary>
    /// Computes the Linux <see cref="ResolveFlags"/> enforced on brokered <c>openat2(2)</c> calls.
    /// </summary>
    public ResolveFlags GetResolveFlags()
    {
        ResolveFlags flags = ResolveFlags.Beneath | ResolveFlags.NoMagicLinks;
        if (NoSymlinks)
        {
            flags |= ResolveFlags.NoSymlinks;
        }

        if (NoCrossMount)
        {
            flags |= ResolveFlags.NoCrossMount;
        }

        return flags;
    }

    /// <summary>
    /// Opens a relative file beneath this directory using Linux <c>openat2(2)</c> after verifying lease validity
    /// and checking that the requested <paramref name="requiredRights"/> are permitted by <see cref="Rights"/>.
    /// </summary>
    /// <param name="relativePath">Relative path beneath the directory (must not be rooted or contain NUL).</param>
    /// <param name="requiredRights">Rights required for the open operation.</param>
    /// <param name="openFlags">Open flags (automatically augmented with <see cref="OpenFlags.CloExec"/>).</param>
    /// <param name="mode">Creation mode when <see cref="OpenFlags.Create"/> is set.</param>
    /// <returns>An <see cref="OwnedFd"/> on success or a <see cref="LinuxError"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if disposed.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown if the lease is revoked or rights are insufficient.</exception>
    public LinuxResult<OwnedFd> OpenRelative(
        string relativePath,
        DirectoryRights requiredRights,
        OpenFlags openFlags = OpenFlags.ReadOnly | OpenFlags.CloExec,
        ulong mode = 0)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        if (requiredRights == DirectoryRights.None || (requiredRights & ~DirectoryRights.All) != 0 ||
            (Rights & requiredRights) != requiredRights)
        {
            throw new UnauthorizedAccessException(
                $"Directory capability '{Name}' holds rights '{Rights}', which do not satisfy required '{requiredRights}'.");
        }

        // Enforce that openFlags cannot exceed granted Rights even if caller passes a narrower requiredRights.
        if ((openFlags & (OpenFlags.WriteOnly | OpenFlags.ReadWrite | OpenFlags.Truncate | OpenFlags.Append)) != 0 &&
            (Rights & DirectoryRights.Write) == 0)
        {
            throw new UnauthorizedAccessException($"Directory capability '{Name}' does not grant Write rights.");
        }

        if ((openFlags & (OpenFlags.Create | OpenFlags.TmpFile)) != 0 && (Rights & DirectoryRights.Create) == 0)
        {
            throw new UnauthorizedAccessException($"Directory capability '{Name}' does not grant Create rights.");
        }

        // O_RDONLY is zero. ReadWrite also grants reads regardless of requiredRights.
        if ((openFlags & OpenFlags.Path) == 0 &&
            (openFlags & OpenFlags.WriteOnly) == 0 &&
            (Rights & ((openFlags & OpenFlags.Directory) != 0 ? DirectoryRights.List : DirectoryRights.Read)) == 0)
        {
            throw new UnauthorizedAccessException($"Directory capability '{Name}' does not grant the requested read access.");
        }

        if (relativePath.StartsWith('/') || relativePath.Contains('\0'))
        {
            return LinuxError.PermissionDenied;
        }

        if (_dirFd is null)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease dirLease = _dirFd.Borrow();
        OpenHow how = OpenHow.Create(openFlags | OpenFlags.CloExec, mode, GetResolveFlags());
        byte[] utf8Path = Encoding.UTF8.GetBytes(relativePath);
        return LinuxFs.OpenAt2(dirLease.Fd, utf8Path, in how);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsFd)
        {
            _dirFd?.Dispose();
        }
    }
}

/// <summary>
/// Mediated process capability handle wrapping a <c>pidfd</c> for brokered monitoring and signaling.
/// Never exposes <c>pidfd_getfd</c> to applications.
/// </summary>
public sealed class ProcessCapability : IDisposable
{
    private readonly OwnedFd? _pidFd;
    private readonly bool _ownsFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="ProcessCapability"/>.
    /// </summary>
    public ProcessCapability(
        int pid,
        CapabilityLease lease,
        bool allowMonitor = true,
        bool allowSignal = false,
        OwnedFd? pidFd = null,
        bool ownsFd = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pid);
        ArgumentNullException.ThrowIfNull(lease);
        Pid = pid;
        Lease = lease;
        AllowMonitor = allowMonitor;
        AllowSignal = allowSignal;
        _pidFd = pidFd;
        _ownsFd = ownsFd;
    }

    /// <summary>Gets the supervised process ID.</summary>
    public int Pid { get; }

    /// <summary>Gets the mediating <see cref="CapabilityLease"/>.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>Gets a value indicating whether exit monitoring is permitted.</summary>
    public bool AllowMonitor { get; }

    /// <summary>Gets a value indicating whether signaling is permitted.</summary>
    public bool AllowSignal { get; }

    /// <summary>
    /// Attenuates this process capability, removing monitoring or signaling rights. Rights can never be added.
    /// </summary>
    public ProcessCapability Attenuate(bool allowMonitor, bool allowSignal)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        return new ProcessCapability(
            Pid,
            Lease,
            AllowMonitor && allowMonitor,
            AllowSignal && allowSignal,
            _pidFd,
            ownsFd: false);
    }

    /// <summary>
    /// Sends a signal to the target process via <c>pidfd_send_signal(2)</c> if allowed by both capability and lease.
    /// </summary>
    /// <param name="signal">Linux signal number (1..64).</param>
    /// <returns>The Linux syscall result.</returns>
    public LinuxResult SendSignal(int signal)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        if (!AllowSignal)
        {
            throw new UnauthorizedAccessException($"Process capability for PID {Pid} does not permit signaling.");
        }

        if (signal is < 1 or > 64)
        {
            return LinuxError.InvalidArgument;
        }

        if (_pidFd is null)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease fdLease = _pidFd.Borrow();
        return PidFd.SendSignal(fdLease.Fd, signal);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsFd)
        {
            _pidFd?.Dispose();
        }
    }
}

/// <summary>
/// Mediated shared-memory capability handle wrapping a size-sealed or immutably sealed <c>memfd</c>.
/// </summary>
public sealed class MemoryCapability : IDisposable
{
    private readonly OwnedFd? _memFd;
    private readonly bool _ownsFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="MemoryCapability"/>.
    /// </summary>
    public MemoryCapability(
        string name,
        long sizeBytes,
        bool isImmutable,
        CapabilityLease lease,
        OwnedFd? memFd = null,
        bool ownsFd = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes);
        ArgumentNullException.ThrowIfNull(lease);

        Name = name;
        SizeBytes = sizeBytes;
        IsImmutable = isImmutable;
        Lease = lease;
        _memFd = memFd;
        _ownsFd = ownsFd;
    }

    /// <summary>Gets the logical memory region name.</summary>
    public string Name { get; }

    /// <summary>Gets the sealed size in bytes.</summary>
    public long SizeBytes { get; }

    /// <summary>Gets a value indicating whether <c>F_SEAL_WRITE</c> immutability is required.</summary>
    public bool IsImmutable { get; }

    /// <summary>Gets the mediating <see cref="CapabilityLease"/>.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>
    /// Verifies that the underlying Linux <c>memfd</c> holds all required kernel seals
    /// (<c>F_SEAL_SHRINK | F_SEAL_GROW</c>, plus <c>F_SEAL_WRITE</c> when <see cref="IsImmutable"/> is <see langword="true"/>).
    /// </summary>
    public LinuxResult<FileSeals> VerifySeals()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        if (_memFd is null)
        {
            return LinuxError.BadFileDescriptor;
        }

        using FdLease lease = _memFd.Borrow();
        var res = MemFd.GetSeals(lease.Fd);
        if (res.IsError)
        {
            return res.Error;
        }

        FileSeals required = FileSeals.Shrink | FileSeals.Grow | (IsImmutable ? FileSeals.Write : FileSeals.None);
        if ((res.Value & required) != required)
        {
            return LinuxError.OperationNotPermitted;
        }

        return res;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsFd)
        {
            _memFd?.Dispose();
        }
    }
}

/// <summary>
/// Mediated device capability handle for a supervisor-authorized Linux device node.
/// Note: closing a broker handle does not revoke a pre-opened FD already handed to a child;
/// reclaiming raw device access requires terminating the component.
/// </summary>
public sealed class DeviceCapability : IDisposable
{
    private readonly OwnedFd? _deviceFd;
    private readonly bool _ownsFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="DeviceCapability"/>.
    /// </summary>
    public DeviceCapability(
        string name,
        string devicePath,
        bool readWrite,
        bool allowIoctl,
        CapabilityLease lease,
        OwnedFd? deviceFd = null,
        bool ownsFd = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(devicePath);
        ArgumentNullException.ThrowIfNull(lease);

        Name = name;
        DevicePath = devicePath;
        ReadWrite = readWrite;
        AllowIoctl = allowIoctl;
        Lease = lease;
        _deviceFd = deviceFd;
        _ownsFd = ownsFd;
    }

    /// <summary>Gets the logical device name.</summary>
    public string Name { get; }

    /// <summary>Gets the supervisor-resolved device node path.</summary>
    public string DevicePath { get; }

    /// <summary>Gets a value indicating whether read-write access is permitted.</summary>
    public bool ReadWrite { get; }

    /// <summary>Gets a value indicating whether device ioctls are permitted.</summary>
    public bool AllowIoctl { get; }

    /// <summary>Gets the mediating <see cref="CapabilityLease"/>.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>
    /// Attenuates this device capability to read-only or non-ioctl access. Rights can never be widened.
    /// </summary>
    public DeviceCapability Attenuate(bool readWrite, bool allowIoctl)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Lease.ThrowIfRevoked();
        return new DeviceCapability(
            Name,
            DevicePath,
            ReadWrite && readWrite,
            AllowIoctl && allowIoctl,
            Lease,
            _deviceFd,
            ownsFd: false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsFd)
        {
            _deviceFd?.Dispose();
        }
    }
}

/// <summary>
/// Pre-authorized service endpoint bound by the broker to a specific launched component instance,
/// generation, and peer credential record.
/// </summary>
public sealed class ServiceEndpoint : IDisposable
{
    private readonly OwnedFd? _socketFd;
    private readonly bool _ownsFd;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="ServiceEndpoint"/>.
    /// </summary>
    public ServiceEndpoint(
        string serviceName,
        CapabilityLease lease,
        OwnedFd? socketFd = null,
        bool ownsFd = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(lease);

        ServiceName = serviceName;
        Lease = lease;
        _socketFd = socketFd;
        _ownsFd = ownsFd;
    }

    /// <summary>Gets the authorized logical service name.</summary>
    public string ServiceName { get; }

    /// <summary>Gets the mediating <see cref="CapabilityLease"/>.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>Gets the component ID bound to this endpoint.</summary>
    public string ComponentId => Lease.ComponentId;

    /// <summary>Gets the generation ID bound to this endpoint.</summary>
    public string GenerationId => Lease.GenerationId;

    /// <summary>
    /// Verifies that kernel-supplied peer credentials (<see cref="UCred"/>) match the launch record
    /// bound to this endpoint's <see cref="Lease"/>.
    /// </summary>
    /// <param name="peerCred">Kernel-supplied peer credentials.</param>
    /// <param name="requireExactPid">Whether to require exact PID match in addition to UID/GID.</param>
    /// <returns><see langword="true"/> if active and credentials match; otherwise <see langword="false"/>.</returns>
    public bool ValidatePeerCredentials(UCred peerCred, bool requireExactPid = true)
    {
        if (Volatile.Read(ref _disposed) != 0 || Lease.IsRevoked)
        {
            return false;
        }

        if (peerCred.Uid != Lease.Uid || peerCred.Gid != Lease.Gid)
        {
            return false;
        }

        if (peerCred.Pid <= 0 || (requireExactPid && (Lease.ProcessId <= 0 || peerCred.Pid != Lease.ProcessId)))
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsFd)
        {
            _socketFd?.Dispose();
        }
    }
}
