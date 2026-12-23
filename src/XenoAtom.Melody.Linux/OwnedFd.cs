using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux;

/// <summary>
/// Represents a non-owning Linux file descriptor value passed to low-level UAPI methods.
/// Callers should obtain a <see cref="BorrowedFd"/> via <see cref="OwnedFd.Borrow"/> so the underlying
/// file descriptor cannot be closed or reused while the syscall is in flight.
/// </summary>
/// <param name="RawFd">The underlying numeric file descriptor.</param>
public readonly record struct BorrowedFd(int RawFd)
{
    /// <summary>
    /// Represents an invalid file descriptor (<c>-1</c>).
    /// </summary>
    public static readonly BorrowedFd Invalid = new(-1);

    /// <summary>
    /// Represents the special <c>AT_FDCWD</c> (<c>-100</c>) sentinel referring to the current working directory.
    /// </summary>
    public static readonly BorrowedFd AtFdCwd = new(-100);

    /// <summary>
    /// Standard input file descriptor (<c>0</c>).
    /// </summary>
    public static readonly BorrowedFd StandardInput = new(0);

    /// <summary>
    /// Standard output file descriptor (<c>1</c>).
    /// </summary>
    public static readonly BorrowedFd StandardOutput = new(1);

    /// <summary>
    /// Standard error file descriptor (<c>2</c>).
    /// </summary>
    public static readonly BorrowedFd StandardError = new(2);

    /// <summary>
    /// Gets a value indicating whether <see cref="RawFd"/> is a non-negative file descriptor.
    /// </summary>
    public bool IsValid => RawFd >= 0;

    /// <summary>
    /// Gets a value indicating whether this descriptor is either valid (<c>&gt;= 0</c>) or <see cref="AtFdCwd"/>.
    /// </summary>
    public bool IsValidDirFd => RawFd >= 0 || RawFd == -100;

    /// <summary>
    /// Creates a <see cref="BorrowedFd"/> from an explicit raw file descriptor number.
    /// </summary>
    /// <param name="rawFd">The raw file descriptor number.</param>
    /// <returns>A <see cref="BorrowedFd"/> wrapping <paramref name="rawFd"/>.</returns>
    public static BorrowedFd FromRaw(int rawFd) => new(rawFd);

    /// <inheritdoc />
    public override string ToString() => RawFd == -100 ? "AT_FDCWD(-100)" : $"fd({RawFd})";
}

/// <summary>
/// Stack-scoped lease keeping an <see cref="OwnedFd"/> alive and preventing FD-number reuse.
/// Copies share one release token; disposing any copy invalidates all copies.
/// </summary>
public ref struct FdLease : IDisposable
{
    private readonly FdPin? _pin;

    internal FdLease(FdPin pin)
    {
        _pin = pin;
    }

    /// <summary>
    /// Gets the leased non-owning file descriptor.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the lease has already been disposed.</exception>
    public BorrowedFd Fd => new(RawFd);

    /// <summary>
    /// Gets the raw numeric file descriptor.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the lease has already been disposed.</exception>
    public int RawFd => _pin?.RawFd ?? throw new ObjectDisposedException(nameof(FdLease));

    /// <summary>
    /// Gets a value indicating whether this lease is currently active.
    /// </summary>
    public bool IsActive => _pin?.IsActive == true;

    /// <summary>
    /// Releases the reference held on the owning <see cref="OwnedFd"/>. Safe to call multiple times.
    /// </summary>
    public void Dispose() => _pin?.Dispose();
}

/// <summary>
/// Heap-allocated lease for asynchronous or cross-call operations (such as <c>io_uring</c> submissions)
/// that must keep an <see cref="OwnedFd"/> alive until terminal completion.
/// </summary>
public sealed class FdPin : IDisposable
{
    private OwnedFd? _owner;
    private readonly int _rawFd;

    internal FdPin(OwnedFd owner, int rawFd)
    {
        _owner = owner;
        _rawFd = rawFd;
    }

    internal bool IsActive => Volatile.Read(ref _owner) is not null;

    /// <summary>
    /// Gets the pinned non-owning file descriptor.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the pin has already been disposed.</exception>
    public BorrowedFd Fd => Volatile.Read(ref _owner) is not null
        ? new BorrowedFd(_rawFd)
        : throw new ObjectDisposedException(nameof(FdPin));

    /// <summary>
    /// Gets the raw numeric file descriptor.
    /// </summary>
    /// <exception cref="ObjectDisposedException">Thrown if the pin has already been disposed.</exception>
    public int RawFd => Volatile.Read(ref _owner) is not null
        ? _rawFd
        : throw new ObjectDisposedException(nameof(FdPin));

    /// <summary>
    /// Releases the reference held on the owning <see cref="OwnedFd"/>. Thread-safe and idempotent.
    /// </summary>
    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        owner?.ReleaseLease();
        GC.SuppressFinalize(this);
    }

    /// <summary>Releases an abandoned lease reference.</summary>
    ~FdPin() => Dispose();
}

/// <summary>
/// Reference-owned Linux file descriptor with <see cref="SafeHandle"/>-backed atomic reference counting,
/// disposal guarding, and double-close protection.
/// </summary>
public sealed class OwnedFd : SafeHandle
{
    private readonly Func<int, int>? _closeOverride;
    private readonly object _lifetimeLock = new();
    private int _leaseCount;
    private int _disposing;
    private int _released;

    /// <summary>
    /// Initializes a new instance of <see cref="OwnedFd"/> taking ownership of <paramref name="rawFd"/>.
    /// </summary>
    /// <param name="rawFd">A valid non-negative Linux file descriptor.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="rawFd"/> is negative.</exception>
    public OwnedFd(int rawFd)
        : this(rawFd, closeOverride: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="OwnedFd"/> with an optional custom close delegate for deterministic testing.
    /// </summary>
    /// <param name="rawFd">A valid non-negative file descriptor number.</param>
    /// <param name="closeOverride">Optional close callback returning 0 on success or negative errno on failure.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="rawFd"/> is negative.</exception>
    internal OwnedFd(int rawFd, Func<int, int>? closeOverride)
        : base(new IntPtr(-1), ownsHandle: true)
    {
        if (rawFd < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rawFd), rawFd, "Owned file descriptor must be non-negative.");
        }

        _closeOverride = closeOverride;
        SetHandle(new IntPtr(rawFd));
    }

    /// <summary>
    /// Creates an <see cref="OwnedFd"/> using a custom close callback. Intended for host-side testing without invoking OS <c>close(2)</c>.
    /// </summary>
    /// <param name="rawFd">A non-negative synthetic descriptor value.</param>
    /// <param name="closeCallback">Callback invoked exactly once when the descriptor is finally released.</param>
    /// <returns>A new <see cref="OwnedFd"/> instance.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="closeCallback"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="rawFd"/> is negative.</exception>
    public static OwnedFd CreateForTesting(int rawFd, Func<int, int> closeCallback)
    {
        ArgumentNullException.ThrowIfNull(closeCallback);
        return new OwnedFd(rawFd, closeCallback);
    }

    /// <inheritdoc />
    public override bool IsInvalid => handle.ToInt64() < 0;

    /// <summary>
    /// Gets or sets whether the thread pool closes the descriptor, so that <see cref="SafeHandle.Dispose()"/> returns at once and never tells about an error.
    /// The last close of some files waits, for example until the disk has freed a large deleted one. This is for a descriptor that somebody else has chosen.
    /// </summary>
    public bool ClosesInBackground { get; set; }

    /// <summary>
    /// Gets the raw numeric file descriptor without acquiring a lease.
    /// Prefer <see cref="Borrow"/> for all syscall invocations so the descriptor cannot be closed concurrently.
    /// </summary>
    /// <returns>The raw file descriptor number, or <c>-1</c> if invalid.</returns>
    public int DangerousGetRawFd() => (int)handle.ToInt64();

    /// <summary>
    /// Acquires a scoped <see cref="FdLease"/> that prevents the underlying descriptor from being closed.
    /// A shared release token is allocated so copying a lease cannot release a reference twice.
    /// </summary>
    /// <returns>An active <see cref="FdLease"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this <see cref="OwnedFd"/> has already been closed or disposed.</exception>
    public FdLease Borrow() => new(Pin());

    /// <summary>
    /// Attempts to acquire a scoped <see cref="FdLease"/> without throwing if the descriptor is already disposed.
    /// </summary>
    /// <param name="lease">When this method returns <see langword="true"/>, receives an active <see cref="FdLease"/>.</param>
    /// <returns><see langword="true"/> if the lease was acquired; otherwise <see langword="false"/>.</returns>
    public bool TryBorrow(out FdLease lease)
    {
        if (Volatile.Read(ref _disposing) != 0 || IsClosed || IsInvalid)
        {
            lease = default;
            return false;
        }

        try
        {
            lease = Borrow();
            return true;
        }
        catch (ObjectDisposedException)
        {
            lease = default;
            return false;
        }
    }

    /// <summary>
    /// Acquires a heap-allocated <see cref="FdPin"/> suitable for asynchronous operations that outlive the current stack frame.
    /// </summary>
    /// <returns>An active <see cref="FdPin"/>.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this <see cref="OwnedFd"/> has already been closed or disposed.</exception>
    public FdPin Pin()
    {
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposing != 0 || IsClosed || IsInvalid, this);
            bool addedRef = false;
            DangerousAddRef(ref addedRef);
            try
            {
                var pin = new FdPin(this, (int)handle);
                _leaseCount++;
                return pin;
            }
            catch
            {
                if (addedRef) DangerousRelease();
                throw;
            }
        }
    }

    /// <summary>
    /// Releases ownership of the underlying file descriptor without closing it, invalidating this handle.
    /// </summary>
    /// <returns>The detached raw file descriptor number.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if this <see cref="OwnedFd"/> is already closed or detached.</exception>
    /// <exception cref="InvalidOperationException">Thrown while a lease or pin is active.</exception>
    public int Detach()
    {
        lock (_lifetimeLock)
        {
            ObjectDisposedException.ThrowIf(_disposing != 0 || IsClosed || IsInvalid, this);
            if (_leaseCount != 0)
            {
                throw new InvalidOperationException("Cannot detach a descriptor while a lease or pin is active.");
            }

            _disposing = 1;
            _released = 1;
            int rawFd = (int)handle;
            SetHandleAsInvalid();
            return rawFd;
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        lock (_lifetimeLock)
        {
            Volatile.Write(ref _disposing, 1);
            base.Dispose(disposing);
        }
    }

    internal void ReleaseLease()
    {
        lock (_lifetimeLock)
        {
            _leaseCount--;
            DangerousRelease();
        }
    }

    /// <inheritdoc />
    protected override bool ReleaseHandle()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return true;
        }

        int rawFd = (int)handle.ToInt64();
        if (rawFd < 0)
        {
            return true;
        }

        if (ClosesInBackground)
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state => state.Owner.Close(state.RawFd), (Owner: this, RawFd: rawFd), preferLocal: false);
            return true;
        }

        int rc = Close(rawFd);
        return rc == 0 || !LinuxError.IsErrorReturn(rc);
    }

    private int Close(int rawFd) => _closeOverride is not null ? _closeOverride(rawFd) : (int)LinuxSyscall.CloseRaw(rawFd);
}
