using XenoAtom.Linux;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Compositor;

/// <summary>
/// Aggregate resource accounting snapshot for <see cref="CompositorSurfaceTable"/>.
/// </summary>
/// <param name="ClientCount">Number of clients currently owning at least one registered surface.</param>
/// <param name="SurfaceCount">Total number of registered surfaces across all clients.</param>
/// <param name="TotalBytes">Total accounted byte footprint across all clients.</param>
public readonly record struct CompositorSurfaceUsage(
    int ClientCount,
    int SurfaceCount,
    ulong TotalBytes);

/// <summary>
/// Owned compositor-side entry for a validated client surface, holding its backing FDs and optional sync fences.
/// </summary>
public sealed class ClientSurfaceEntry : IDisposable
{
    private readonly OwnedFd[] _backingFds;
    private OwnedFd? _acquireFence;
    private OwnedFd? _releaseFence;
    private bool _disposed;
    private readonly CompositorSurfaceTable _table;

    internal ClientSurfaceEntry(
        CompositorSurfaceTable table,
        ClientSurfaceDescriptor descriptor,
        ulong accountedBytes,
        OwnedFd[] backingFds,
        OwnedFd? acquireFence,
        OwnedFd? releaseFence)
    {
        _table = table;
        Descriptor = descriptor;
        AccountedBytes = accountedBytes;
        _backingFds = backingFds;
        _acquireFence = acquireFence;
        _releaseFence = releaseFence;
    }

    /// <summary>Gets the validated client surface descriptor.</summary>
    public ClientSurfaceDescriptor Descriptor { get; }

    /// <summary>Gets the byte footprint accounted against client and global quotas.</summary>
    public ulong AccountedBytes { get; }

    /// <summary>Gets the number of owned backing file descriptors.</summary>
    public int BackingFdCount => _backingFds.Length;

    /// <summary>Gets whether this entry owns an explicit acquire fence FD.</summary>
    public bool HasAcquireFence => _acquireFence is not null && !_disposed;

    /// <summary>Gets whether this entry owns an explicit release fence FD.</summary>
    public bool HasReleaseFence => _releaseFence is not null && !_disposed;

    /// <summary>Gets whether this surface entry has been disposed.</summary>
    public bool IsDisposed => _disposed;

    /// <summary>
    /// Borrows a scoped <see cref="FdLease"/> for backing FD <paramref name="index"/>.
    /// </summary>
    /// <param name="index">Zero-based backing FD index.</param>
    /// <returns>An active <see cref="FdLease"/>.</returns>
    public FdLease BorrowBackingFd(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _backingFds[index].Borrow();
    }

    /// <summary>
    /// Attempts to borrow backing FD <paramref name="index"/> of a surface that its client can replace at any time.
    /// </summary>
    /// <param name="index">Zero-based backing FD index.</param>
    /// <param name="lease">Receives the lease when the surface is still registered.</param>
    /// <returns><see langword="true"/> if the FD is leased; <see langword="false"/> if the surface has been disposed.</returns>
    public bool TryBorrowBackingFd(int index, out FdLease lease) => _backingFds[index].TryBorrow(out lease);

    /// <summary>
    /// Attempts to borrow a scoped <see cref="FdLease"/> for the optional acquire fence FD.
    /// </summary>
    /// <param name="lease">Receives the lease when present.</param>
    /// <returns><see langword="true"/> if an acquire fence is attached and leased; otherwise <see langword="false"/>.</returns>
    public bool TryBorrowAcquireFence(out FdLease lease)
    {
        var fence = _acquireFence;
        if (_disposed || fence is null)
        {
            lease = default;
            return false;
        }

        return fence.TryBorrow(out lease);
    }

    /// <summary>
    /// Replaces or attaches a release fence FD, disposing any previous release fence.
    /// </summary>
    /// <param name="releaseFence">New owned release fence FD, or <see langword="null"/> to clear.</param>
    /// <exception cref="ObjectDisposedException">This entry has been disposed.</exception>
    /// <exception cref="ArgumentException">The new fence is invalid or already owned. Ownership stays with the caller on rejection.</exception>
    public void SetReleaseFence(OwnedFd? releaseFence)
    {
        _table.SetReleaseFence(this, releaseFence);
    }

    internal ReadOnlySpan<OwnedFd> BackingFds => _backingFds;
    internal OwnedFd? AcquireFence => _acquireFence;
    internal OwnedFd? ReleaseFence { get => _releaseFence; set => _releaseFence = value; }

    /// <summary>
    /// Disposes all owned backing FDs and sync fence FDs.
    /// </summary>
    public void Dispose() => _table.DisposeEntry(this);

    internal void DisposeResources()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Exchange(ref _acquireFence, null)?.Dispose();
        Interlocked.Exchange(ref _releaseFence, null)?.Dispose();
        for (int i = 0; i < _backingFds.Length; i++)
        {
            _backingFds[i].Dispose();
        }
    }
}

/// <summary>
/// Thread-safe compositor surface registry enforcing <see cref="SurfaceQuotaPolicy"/>, tracking FD ownership,
/// and performing atomic peer-death cleanup when a client disconnects or terminates.
/// </summary>
public sealed class CompositorSurfaceTable : IDisposable
{
    private sealed class ClientBucket
    {
        public readonly Dictionary<uint, ClientSurfaceEntry> Surfaces = new();
        public ulong TotalBytes;
    }

    private readonly object _lock = new();
    private readonly Dictionary<uint, ClientBucket> _clients = new();
    private readonly SurfaceQuotaPolicy _policy;
    private readonly HashSet<OwnedFd> _ownedFds = new(ReferenceEqualityComparer.Instance);
    private readonly Func<OwnedFd, SurfaceBackingKind, SurfaceBackingInfo> _inspectBacking;
    private readonly Func<OwnedFd, bool> _isSyncFile;
    private ulong _totalBytes;
    private int _totalSurfaces;
    private bool _disposed;

    /// <summary>
    /// Initializes a new <see cref="CompositorSurfaceTable"/> with optional <paramref name="policy"/>.
    /// </summary>
    /// <param name="policy">Validation and quota policy (defaults to <see cref="SurfaceQuotaPolicy"/> defaults).</param>
    public CompositorSurfaceTable(SurfaceQuotaPolicy? policy = null)
        : this(policy, SurfaceBackingInfo.Read, SurfaceBackingInfo.IsSyncFile)
    {
    }

    internal CompositorSurfaceTable(
        SurfaceQuotaPolicy? policy,
        Func<OwnedFd, SurfaceBackingKind, SurfaceBackingInfo> inspectBacking,
        Func<OwnedFd, bool> isSyncFile)
    {
        _policy = policy ?? new SurfaceQuotaPolicy();
        _inspectBacking = inspectBacking;
        _isSyncFile = isSyncFile;
    }

    /// <summary>Gets the active quota policy.</summary>
    public SurfaceQuotaPolicy Policy => _policy;

    /// <summary>Gets the current aggregate client, surface, and byte usage.</summary>
    public CompositorSurfaceUsage GetUsage()
    {
        lock (_lock)
        {
            return new CompositorSurfaceUsage(_clients.Count, _totalSurfaces, _totalBytes);
        }
    }

    /// <summary>
    /// Returns the number of live surfaces and total bytes accounted to <paramref name="clientId"/>.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <returns>A tuple of <c>(SurfaceCount, TotalBytes)</c>.</returns>
    public (int SurfaceCount, ulong TotalBytes) GetClientUsage(uint clientId)
    {
        lock (_lock)
        {
            return _clients.TryGetValue(clientId, out var bucket)
                ? (bucket.Surfaces.Count, bucket.TotalBytes)
                : (0, 0UL);
        }
    }

    /// <summary>
    /// Validates and registers (or atomically replaces) a client surface.
    /// Ownership of <paramref name="backingFds"/>, <paramref name="acquireFence"/>, and <paramref name="releaseFence"/>
    /// is always consumed by this call: on validation failure they are disposed immediately so hostile or malformed
    /// submissions can never leak descriptors.
    /// Already-owned FD references are rejected without closing the existing surface's resources.
    /// Backing sizes, seals and fence types are verified from the kernel, not trusted from the descriptor.
    /// </summary>
    /// <param name="descriptor">Surface metadata descriptor.</param>
    /// <param name="backingFds">Owned backing file descriptors (must cover every plane's <c>FdIndex</c>).</param>
    /// <param name="acquireFence">Optional owned acquire <c>sync_file</c> fence FD.</param>
    /// <param name="releaseFence">Optional owned release <c>sync_file</c> fence FD.</param>
    /// <param name="entry">Receives the registered <see cref="ClientSurfaceEntry"/> on success.</param>
    /// <returns>The <see cref="SurfaceValidationResult"/>.</returns>
    public SurfaceValidationResult TryRegisterSurface(
        ClientSurfaceDescriptor descriptor,
        OwnedFd[] backingFds,
        OwnedFd? acquireFence,
        OwnedFd? releaseFence,
        out ClientSurfaceEntry? entry)
    {
        entry = null;

        lock (_lock)
        {
            bool ownershipTransferred = false;
            try
            {
                ArgumentNullException.ThrowIfNull(descriptor);
                ArgumentNullException.ThrowIfNull(backingFds);
                backingFds = (OwnedFd[])backingFds.Clone();
                if (_disposed)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.QuotaExceeded, "CompositorSurfaceTable has been disposed.");
                }

                // Ensure supplied backing FD array covers every referenced plane FD index.
                if (backingFds.Length is < 1 or > 4)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "At least one backing FD must be supplied.");
                }

                var supplied = new HashSet<OwnedFd>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < backingFds.Length; i++)
                {
                    if (backingFds[i] is null || backingFds[i].IsInvalid || backingFds[i].IsClosed ||
                        !supplied.Add(backingFds[i]) || _ownedFds.Contains(backingFds[i]))
                    {
                        return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, $"Backing FD #{i} is null or closed.");
                    }
                }

                foreach (var fence in new[] { acquireFence, releaseFence })
                {
                    if (fence is not null &&
                        (fence.IsClosed || fence.IsInvalid || !supplied.Add(fence) || _ownedFds.Contains(fence) || !_isSyncFile(fence)))
                    {
                        return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "A fence is closed, aliased, already owned, or not a sync_file.");
                    }
                }

                if (descriptor.Planes is null || descriptor.Planes.Count is < 1 or > 4)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidPlaneCount, "One to four planes are required.");
                }

                // Snapshot mutable caller collections before validating or retaining them.
                descriptor = descriptor with { Planes = Array.AsReadOnly(descriptor.Planes.ToArray()) };
                int usedFds = 0;
                foreach (var plane in descriptor.Planes)
                {
                    if (plane.FdIndex < 0 || plane.FdIndex >= backingFds.Length)
                    {
                        return SurfaceValidationResult.Fail(
                            SurfaceValidationError.InvalidFdIndex,
                            $"Plane references FD index {plane.FdIndex}, but only {backingFds.Length} backing FD(s) were supplied.");
                    }
                    usedFds |= 1 << plane.FdIndex;
                }
                if (usedFds != (1 << backingFds.Length) - 1)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "Every supplied backing FD must be referenced.");
                }

                if (descriptor.HasAcquireFence && acquireFence is null)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "Descriptor declares an acquire fence, but none was provided.");
                }

                if (descriptor.HasReleaseFence && releaseFence is null)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "Descriptor declares a release fence, but none was provided.");
                }

                var sizes = new ulong[backingFds.Length];
                var identities = new HashSet<(uint, uint, ulong)>();
                var commonSeals = ~FileSeals.None;
                try
                {
                    for (int i = 0; i < backingFds.Length; i++)
                    {
                        var info = _inspectBacking(backingFds[i], descriptor.BackingKind);
                        if (!identities.Add((info.DeviceMajor, info.DeviceMinor, info.Inode)))
                        {
                            return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, "Planes sharing one backing file must use the same FD index.");
                        }
                        sizes[i] = info.Size;
                        commonSeals &= info.Seals;
                    }
                }
                catch (InvalidOperationException ex)
                {
                    return SurfaceValidationResult.Fail(SurfaceValidationError.InvalidFdIndex, ex.Message);
                }
                descriptor = descriptor with
                {
                    BackingFileSizes = Array.AsReadOnly(sizes),
                    MemFdSeals = commonSeals,
                    HasAcquireFence = acquireFence is not null,
                    HasReleaseFence = releaseFence is not null,
                };

                ClientSurfaceEntry? replacedEntry = null;
                SurfaceValidationResult validation;

                _clients.TryGetValue(descriptor.ClientId, out var bucket);
                int curClientCount = bucket?.Surfaces.Count ?? 0;
                ulong curClientBytes = bucket?.TotalBytes ?? 0UL;
                ulong curTotalBytes = _totalBytes;

                // If replacing an existing surface ID for the same client, exclude its old footprint from quota check.
                if (bucket is not null && bucket.Surfaces.TryGetValue(descriptor.SurfaceId, out var existing))
                {
                    curClientCount--;
                    curClientBytes -= existing.AccountedBytes;
                    curTotalBytes -= existing.AccountedBytes;
                    replacedEntry = existing;
                }

                validation = ClientSurfaceValidator.Validate(
                    descriptor,
                    _policy,
                    curClientCount,
                    curClientBytes,
                    curTotalBytes);

                if (!validation.IsValid)
                {
                    return validation;
                }

                var newEntry = new ClientSurfaceEntry(
                    this,
                    descriptor,
                    validation.ComputedByteSize,
                    backingFds,
                    acquireFence,
                    releaseFence);

                if (bucket is null)
                {
                    bucket = new ClientBucket();
                    _clients[descriptor.ClientId] = bucket;
                }
                // Publish only after validation/allocation succeeded, leaving a rejected replacement intact.
                bucket.Surfaces[descriptor.SurfaceId] = newEntry;
                foreach (var fd in supplied)
                {
                    _ownedFds.Add(fd);
                }
                if (replacedEntry is not null)
                {
                    bucket.TotalBytes -= replacedEntry.AccountedBytes;
                    _totalBytes -= replacedEntry.AccountedBytes;
                    _totalSurfaces--;
                }

                bucket.TotalBytes += newEntry.AccountedBytes;
                _totalBytes += newEntry.AccountedBytes;
                _totalSurfaces++;

                entry = newEntry;
                ownershipTransferred = true;

                replacedEntry?.Dispose();
                return validation;
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    DisposeUnowned(acquireFence);
                    DisposeUnowned(releaseFence);
                    for (int i = 0; i < (backingFds?.Length ?? 0); i++)
                    {
                        DisposeUnowned(backingFds![i]);
                    }
                }
            }
        }
    }

    private void DisposeUnowned(OwnedFd? fd)
    {
        if (fd is not null && !_ownedFds.Contains(fd))
        {
            fd.Dispose();
        }
    }

    internal void SetReleaseFence(ClientSurfaceEntry entry, OwnedFd? fence)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(entry.IsDisposed, entry);
            if (ReferenceEquals(entry.ReleaseFence, fence))
            {
                return;
            }
            if (fence is not null && (fence.IsClosed || fence.IsInvalid || _ownedFds.Contains(fence) || !_isSyncFile(fence)))
            {
                throw new ArgumentException("The release fence must be a live, uniquely owned sync_file.", nameof(fence));
            }
            if (fence is not null) _ownedFds.Add(fence);
            var previous = entry.ReleaseFence;
            entry.ReleaseFence = fence;
            if (previous is not null)
            {
                _ownedFds.Remove(previous);
                previous.Dispose();
            }
        }
    }

    internal void DisposeEntry(ClientSurfaceEntry entry)
    {
        lock (_lock)
        {
            if (entry.IsDisposed) return;
            var descriptor = entry.Descriptor;
            if (_clients.TryGetValue(descriptor.ClientId, out var bucket) &&
                bucket.Surfaces.TryGetValue(descriptor.SurfaceId, out var current) && ReferenceEquals(current, entry))
            {
                bucket.Surfaces.Remove(descriptor.SurfaceId);
                bucket.TotalBytes -= entry.AccountedBytes;
                _totalBytes -= entry.AccountedBytes;
                _totalSurfaces--;
                if (bucket.Surfaces.Count == 0) _clients.Remove(descriptor.ClientId);
            }
            foreach (var fd in entry.BackingFds) _ownedFds.Remove(fd);
            if (entry.AcquireFence is { } acquire) _ownedFds.Remove(acquire);
            if (entry.ReleaseFence is { } release) _ownedFds.Remove(release);
            entry.DisposeResources();
        }
    }

    /// <summary>
    /// Looks up an active surface entry by <paramref name="clientId"/> and <paramref name="surfaceId"/>.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="surfaceId">Surface identifier.</param>
    /// <param name="entry">Receives the surface entry if found.</param>
    /// <returns><see langword="true"/> if found; otherwise <see langword="false"/>.</returns>
    public bool TryGetSurface(uint clientId, uint surfaceId, out ClientSurfaceEntry? entry)
    {
        lock (_lock)
        {
            if (_clients.TryGetValue(clientId, out var bucket) &&
                bucket.Surfaces.TryGetValue(surfaceId, out entry))
            {
                return true;
            }

            entry = null;
            return false;
        }
    }

    /// <summary>
    /// Removes and disposes a single registered surface, releasing its backing FDs, fences, and quota accounting.
    /// </summary>
    /// <param name="clientId">Client identifier.</param>
    /// <param name="surfaceId">Surface identifier.</param>
    /// <returns><see langword="true"/> if the surface existed and was removed; otherwise <see langword="false"/>.</returns>
    public bool RemoveSurface(uint clientId, uint surfaceId)
    {
        ClientSurfaceEntry? removed = null;

        lock (_lock)
        {
            if (_clients.TryGetValue(clientId, out var bucket) &&
                bucket.Surfaces.Remove(surfaceId, out removed))
            {
                bucket.TotalBytes -= removed.AccountedBytes;
                _totalBytes -= removed.AccountedBytes;
                _totalSurfaces--;

                if (bucket.Surfaces.Count == 0)
                {
                    _clients.Remove(clientId);
                }
            }
        }

        if (removed is not null)
        {
            removed.Dispose();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Performs peer-death cleanup for <paramref name="clientId"/>, removing and disposing every surface,
    /// backing FD, and fence owned by that client and releasing all associated quotas.
    /// </summary>
    /// <param name="clientId">Identifier of the disconnected or terminated client.</param>
    /// <returns>The number of surfaces cleaned up.</returns>
    public int CleanupClient(uint clientId)
    {
        List<ClientSurfaceEntry>? toDispose = null;

        lock (_lock)
        {
            if (_clients.Remove(clientId, out var bucket))
            {
                toDispose = new List<ClientSurfaceEntry>(bucket.Surfaces.Values);
                _totalBytes -= bucket.TotalBytes;
                _totalSurfaces -= bucket.Surfaces.Count;
            }
        }

        if (toDispose is null)
        {
            return 0;
        }

        foreach (var entry in toDispose)
        {
            entry.Dispose();
        }

        return toDispose.Count;
    }

    /// <summary>
    /// Disposes all registered surfaces and owned descriptors across all clients.
    /// </summary>
    public void Dispose()
    {
        List<ClientSurfaceEntry> allEntries;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            allEntries = new List<ClientSurfaceEntry>(_totalSurfaces);
            foreach (var bucket in _clients.Values)
            {
                allEntries.AddRange(bucket.Surfaces.Values);
            }

            _clients.Clear();
            _totalBytes = 0;
            _totalSurfaces = 0;
        }

        foreach (var entry in allEntries)
        {
            entry.Dispose();
        }
    }
}