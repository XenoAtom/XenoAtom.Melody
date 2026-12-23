using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Graphics.Drm;

/// <summary>
/// Manages an active DRM/KMS display output (connector, CRTC, primary plane, mode blob), supporting Atomic KMS
/// with <c>DRM_MODE_ATOMIC_TEST_ONLY</c> validation, <c>drmModeDirtyFB</c> flushes for virtual GPUs (such as QEMU
/// <c>virtio-gpu</c>), page-flip event synchronization, legacy <c>drmModeSetCrtc</c> fallback, and clean CRTC restore on disposal.
/// </summary>
public sealed unsafe class KmsOutput : IDisposable
{
    private readonly DrmDevice _device;
    private readonly bool _ownsDevice;
    private readonly KmsSelectionResult _selection;
    private readonly libdrm.drmModeModeInfo _nativeMode;
    private readonly SavedCrtcState? _savedCrtc;
    private readonly OwnedFd? _epollFd;
    private uint _modeBlobId;
    private bool _modesetCommitted;
    private bool _useAtomic;
    private bool _presentationFailed;
    private bool _disposed;

    private readonly record struct SavedCrtcState(
        uint CrtcId,
        uint BufferId,
        uint X,
        uint Y,
        uint[] ConnectorIds,
        libdrm.drmModeModeInfo Mode,
        bool ModeValid);

    private KmsOutput(
        DrmDevice device,
        bool ownsDevice,
        KmsSelectionResult selection,
        libdrm.drmModeModeInfo nativeMode,
        SavedCrtcState? savedCrtc,
        uint modeBlobId,
        OwnedFd? epollFd)
    {
        _device = device;
        _ownsDevice = ownsDevice;
        _selection = selection;
        _nativeMode = nativeMode;
        _savedCrtc = savedCrtc;
        _modeBlobId = modeBlobId;
        _epollFd = epollFd;
        _useAtomic = selection.CanUseAtomic && modeBlobId != 0;
    }

    /// <summary>Gets the underlying open <see cref="DrmDevice"/>.</summary>
    public DrmDevice Device => _device;

    /// <summary>Gets the selected connector, mode, CRTC, plane, and atomic property mapping.</summary>
    public KmsSelectionResult Selection => _selection;

    /// <summary>Gets the active mode width in pixels.</summary>
    public int Width => _selection.Mode.Width;

    /// <summary>Gets the active mode height in pixels.</summary>
    public int Height => _selection.Mode.Height;

    /// <summary>Gets the active mode refresh rate in Hz.</summary>
    public int RefreshHz => _selection.Mode.RefreshHz;

    /// <summary>Gets whether atomic KMS commits are active (false indicates legacy CRTC fallback).</summary>
    public bool IsAtomicActive => _useAtomic;

    /// <summary>Gets the format/modifier set supported by the selected primary plane.</summary>
    public DrmFormatModifierSet PrimaryPlaneFormats =>
        _selection.PrimaryPlane?.FormatsWithModifiers ?? DrmFormatModifierSet.Empty;

    /// <summary>
    /// Probes DRM resources on <paramref name="device"/> and initializes a <see cref="KmsOutput"/> for the best connected display.
    /// </summary>
    /// <param name="device">Open primary DRM device.</param>
    /// <param name="ownsDevice">When <see langword="true"/>, disposing this output also disposes <paramref name="device"/>.</param>
    /// <param name="preferredWidth">Optional preferred width hint (0 for connector default).</param>
    /// <param name="preferredHeight">Optional preferred height hint (0 for connector default).</param>
    /// <returns>An initialized <see cref="KmsOutput"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="device"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when no connected connector, mode, or CRTC can be found.</exception>
    public static KmsOutput Open(
        DrmDevice device,
        bool ownsDevice = false,
        int preferredWidth = 0,
        int preferredHeight = 0)
    {
        ArgumentNullException.ThrowIfNull(device);
        using var lease = device.BorrowFd();
        int fd = lease.RawFd;

        libdrm.drmModeRes* res = libdrm.drmModeGetResources(fd);
        if (res is null)
        {
            throw new InvalidOperationException($"drmModeGetResources failed on '{device.NodeInfo.DevicePath}'.");
        }

        try
        {
            var (connectors, encoders, crtcs, planes, nativeModesByConnector) = DrmResources.Read(fd, res);

            var selection = DrmModeSelector.SelectOutput(
                connectors,
                encoders,
                crtcs,
                planes,
                device.HasAtomicModeset,
                preferredWidth,
                preferredHeight);

            if (selection is null)
            {
                throw new InvalidOperationException($"No connected DRM display output found on '{device.NodeInfo.DevicePath}'.");
            }

            var nativeMode = nativeModesByConnector[selection.Connector.ConnectorId][selection.Mode.ModeIndex];

            // Capture existing CRTC configuration for clean restore on teardown.
            SavedCrtcState? savedCrtc = null;
            libdrm.drmModeCrtc* prevCrtc = libdrm.drmModeGetCrtc(fd, selection.Crtc.CrtcId);
            if (prevCrtc is not null)
            {
                try
                {
                    savedCrtc = new SavedCrtcState(
                        prevCrtc->crtc_id,
                        prevCrtc->buffer_id,
                        prevCrtc->x,
                        prevCrtc->y,
                        connectors.Where(c => encoders.Any(e => e.EncoderId == c.CurrentEncoderId && e.CurrentCrtcId == prevCrtc->crtc_id))
                            .Select(c => c.ConnectorId).ToArray(),
                        prevCrtc->mode,
                        prevCrtc->mode_valid != 0);
                }
                finally
                {
                    libdrm.drmModeFreeCrtc(prevCrtc);
                }
            }

            uint modeBlobId = 0;
            OwnedFd? epollFd = null;
            try
            {
                if (selection.CanUseAtomic)
                {
                    var modeCopy = nativeMode;
                    if (libdrm.drmModeCreatePropertyBlob(fd, &modeCopy, (nuint)sizeof(libdrm.drmModeModeInfo), &modeBlobId) != 0)
                    {
                        modeBlobId = 0;
                    }
                }

                var epollRes = Epoll.Create();
                if (epollRes.IsSuccess)
                {
                    epollFd = epollRes.Value;
                    using var epLease = epollFd.Borrow();
                    var addRes = Epoll.Add(epLease.Fd, lease.Fd, EpollEvents.In, 1UL);
                    if (addRes.IsError)
                    {
                        epollFd.Dispose();
                        epollFd = null;
                    }
                }

                return new KmsOutput(device, ownsDevice, selection, nativeMode, savedCrtc, modeBlobId, epollFd);
            }
            catch
            {
                epollFd?.Dispose();
                if (modeBlobId != 0)
                {
                    _ = libdrm.drmModeDestroyPropertyBlob(fd, modeBlobId);
                }
                throw;
            }
        }
        finally
        {
            libdrm.drmModeFreeResources(res);
        }
    }

    /// <summary>
    /// Validates whether presenting <paramref name="framebufferId"/> succeeds with <c>DRM_MODE_ATOMIC_TEST_ONLY</c>.
    /// Returns <see langword="false"/> if atomic KMS is inactive or if the kernel rejects the state.
    /// </summary>
    /// <param name="framebufferId">KMS framebuffer ID to test.</param>
    /// <param name="allowModeset">Whether to include <c>DRM_MODE_ATOMIC_ALLOW_MODESET</c>.</param>
    /// <returns><see langword="true"/> if atomic validation succeeded; otherwise <see langword="false"/>.</returns>
    public bool TestAtomicCommit(uint framebufferId, bool allowModeset = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_useAtomic || _selection.AtomicProperties is null || _selection.PrimaryPlane is null)
        {
            return false;
        }

        using var lease = _device.BorrowFd();
        int outFence = -1;
        return TryCommitAtomic(
            lease.RawFd,
            framebufferId,
            inFenceFd: -1,
            outFencePtr: null,
            flags: (uint)libdrm.DRM_MODE_ATOMIC_TEST_ONLY |
                   (allowModeset ? (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET : 0u),
            userData: null,
            out outFence) == 0;
    }

    /// <summary>
    /// Flushes dirty regions via <c>drmModeDirtyFB</c> (essential for QEMU <c>virtio-gpu</c> scanout updates)
    /// and presents <paramref name="framebufferId"/> using Atomic KMS (with automatic legacy <c>drmModeSetCrtc</c> fallback).
    /// </summary>
    /// <param name="framebufferId">KMS framebuffer ID to scan out.</param>
    /// <param name="inFenceFd">Optional explicit <c>sync_file</c> acquire fence FD (<c>-1</c> if none).</param>
    /// <param name="outFenceFd">Receives an optional KMS <c>OUT_FENCE_FD</c> (<c>-1</c> if not exported).</param>
    /// <param name="pageFlipTimeoutMs">Maximum time in milliseconds to wait for page-flip completion.</param>
    /// <exception cref="ObjectDisposedException">Thrown if this output has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when both atomic and legacy presentation fail.</exception>
    /// <exception cref="TimeoutException">The flip did not complete; the output must be restored before reuse.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is negative or the framebuffer is zero.</exception>
    public void PresentFramebuffer(
        uint framebufferId,
        int inFenceFd,
        out int outFenceFd,
        int pageFlipTimeoutMs = 2000) =>
        PresentFramebuffer(framebufferId, inFenceFd, out outFenceFd, pageFlipTimeoutMs, flushDirty: true);

    internal void PresentFramebuffer(
        uint framebufferId, int inFenceFd, out int outFenceFd, int pageFlipTimeoutMs, bool flushDirty)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        outFenceFd = -1;
        ArgumentOutOfRangeException.ThrowIfNegative(pageFlipTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfZero(framebufferId);
        if (_presentationFailed)
        {
            throw new InvalidOperationException("A previous presentation failed; restore the output before reusing its buffers.");
        }
        if (inFenceFd >= 0 && (!_useAtomic || _selection.AtomicProperties?.SupportsInFence != true))
        {
            throw new InvalidOperationException("This output cannot consume an explicit acquire fence.");
        }

        using var lease = _device.BorrowFd();
        int fd = lease.RawFd;

        try
        {
            // Notify virtual/damage-tracking drivers (e.g. QEMU virtio-gpu) that the full FB changed.
            if (flushDirty)
            {
                FlushDirtyFb(fd, framebufferId);
            }

            if (_useAtomic && _selection.AtomicProperties is not null && _selection.PrimaryPlane is not null)
            {
                if (TryPresentAtomic(fd, framebufferId, inFenceFd, out outFenceFd, pageFlipTimeoutMs))
                {
                    return;
                }

                // If initial atomic modeset fails, downgrade cleanly to legacy CRTC mode.
                if (!_modesetCommitted && inFenceFd < 0)
                {
                    _useAtomic = false;
                }
                else
                {
                    throw new InvalidOperationException($"Atomic KMS page flip failed for framebuffer {framebufferId}.");
                }
            }

            PresentLegacy(fd, framebufferId, pageFlipTimeoutMs);
        }
        catch
        {
            _presentationFailed = true;
            if (outFenceFd >= 0)
            {
                using var unusedFence = new OwnedFd(outFenceFd);
                outFenceFd = -1;
            }
            throw;
        }
    }

    private bool TryPresentAtomic(
        int fd,
        uint framebufferId,
        int inFenceFd,
        out int outFenceFd,
        int pageFlipTimeoutMs)
    {
        outFenceFd = -1;
        bool needModeset = !_modesetCommitted;

        if (needModeset)
        {
            int testRc = TryCommitAtomic(
                fd,
                framebufferId,
                inFenceFd: -1,
                outFencePtr: null,
                flags: (uint)(libdrm.DRM_MODE_ATOMIC_TEST_ONLY | libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET),
                userData: null,
                out _);

            if (testRc != 0)
            {
                return false;
            }

            int rawOutFence = -1;
            int* pOutFence = _selection.AtomicProperties!.SupportsOutFence ? &rawOutFence : null;
            int modesetRc = TryCommitAtomic(
                fd,
                framebufferId,
                inFenceFd,
                pOutFence,
                flags: (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET,
                userData: null,
                out outFenceFd);

            if (modesetRc != 0)
            {
                return false;
            }

            _modesetCommitted = true;
            return true;
        }

        // Without a poller use a blocking commit, never a fire-and-forget flip.
        if (_epollFd is null)
        {
            return TryCommitAtomic(fd, framebufferId, inFenceFd, null, 0, null, out outFenceFd) == 0;
        }

        nuint flipToken = PageFlipEvents.NewToken();
        int rawFlipOutFence = -1;
        int* pFlipOutFence = _selection.AtomicProperties!.SupportsOutFence ? &rawFlipOutFence : null;

        uint commitFlags = (uint)libdrm.DRM_MODE_ATOMIC_NONBLOCK | (uint)libdrm.DRM_MODE_PAGE_FLIP_EVENT;
        int rc = TryCommitAtomic(fd, framebufferId, inFenceFd, pFlipOutFence, commitFlags, (void*)flipToken, out outFenceFd);
        if (rc == 0)
        {
            WaitForPageFlip(fd, flipToken, pageFlipTimeoutMs);
            return true;
        }

        // Some virtual drivers reject NONBLOCK|PAGE_FLIP_EVENT; retry synchronous atomic commit.
        rc = TryCommitAtomic(fd, framebufferId, inFenceFd, pFlipOutFence, flags: 0, userData: null, out outFenceFd);
        return rc == 0;
    }

    private int TryCommitAtomic(
        int fd,
        uint framebufferId,
        int inFenceFd,
        int* outFencePtr,
        uint flags,
        void* userData,
        out int outFenceFd)
    {
        outFenceFd = -1;
        var props = _selection.AtomicProperties!;
        var plane = _selection.PrimaryPlane!;
        uint connId = _selection.Connector.ConnectorId;
        uint crtcId = _selection.Crtc.CrtcId;

        var req = libdrm.drmModeAtomicAlloc();
        if (req.Value.Handle == 0)
        {
            return -1;
        }

        try
        {
            bool includeModesetProps = (flags & (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET) != 0;
            if (includeModesetProps)
            {
                if (libdrm.drmModeAtomicAddProperty(req, connId, props.ConnectorCrtcId, crtcId) < 0 ||
                    libdrm.drmModeAtomicAddProperty(req, crtcId, props.CrtcActive, 1UL) < 0 ||
                    libdrm.drmModeAtomicAddProperty(req, crtcId, props.CrtcModeId, _modeBlobId) < 0)
                {
                    return -1;
                }
            }

            if (outFencePtr is not null && props.SupportsOutFence)
            {
                *outFencePtr = -1;
                if (libdrm.drmModeAtomicAddProperty(req, crtcId, props.CrtcOutFencePtr, (ulong)(nuint)outFencePtr) < 0)
                {
                    return -1;
                }
            }

            ulong srcW16 = ((ulong)(uint)Width) << 16;
            ulong srcH16 = ((ulong)(uint)Height) << 16;

            if (libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneFbId, framebufferId) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneCrtcId, crtcId) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneSrcX, 0UL) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneSrcY, 0UL) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneSrcW, srcW16) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneSrcH, srcH16) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneCrtcX, 0UL) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneCrtcY, 0UL) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneCrtcW, (ulong)(uint)Width) < 0 ||
                libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneCrtcH, (ulong)(uint)Height) < 0)
            {
                return -1;
            }

            if (inFenceFd >= 0 && props.SupportsInFence)
            {
                if (libdrm.drmModeAtomicAddProperty(req, plane.PlaneId, props.PlaneInFenceFd, (ulong)(long)inFenceFd) < 0)
                {
                    return -1;
                }
            }

            int rc = libdrm.drmModeAtomicCommit(fd, req, flags, userData);
            if (rc == 0 && outFencePtr is not null && *outFencePtr >= 0)
            {
                outFenceFd = *outFencePtr;
            }
            else if (outFencePtr is not null && *outFencePtr >= 0)
            {
                using var unusedFence = new OwnedFd(*outFencePtr);
                *outFencePtr = -1;
            }

            return rc;
        }
        finally
        {
            libdrm.drmModeAtomicFree(req);
        }
    }

    private void PresentLegacy(int fd, uint framebufferId, int pageFlipTimeoutMs)
    {
        uint connId = _selection.Connector.ConnectorId;
        uint crtcId = _selection.Crtc.CrtcId;

        if (!_modesetCommitted || _epollFd is null)
        {
            var modeCopy = _nativeMode;
            int rc = libdrm.drmModeSetCrtc(fd, crtcId, framebufferId, 0, 0, &connId, 1, &modeCopy);
            if (rc != 0)
            {
                throw new InvalidOperationException($"Legacy drmModeSetCrtc failed for CRTC {crtcId}, FB {framebufferId} (rc={rc}).");
            }

            _modesetCommitted = true;
            return;
        }

        nuint flipToken = PageFlipEvents.NewToken();
        int flipRc = libdrm.drmModePageFlip(
            fd,
            crtcId,
            framebufferId,
            (uint)libdrm.DRM_MODE_PAGE_FLIP_EVENT,
            (void*)flipToken);

        if (flipRc == 0)
        {
            WaitForPageFlip(fd, flipToken, pageFlipTimeoutMs);
            return;
        }

        // Fallback to direct CRTC set when page-flip is not supported by the driver.
        var modeCopy2 = _nativeMode;
        int setRc = libdrm.drmModeSetCrtc(fd, crtcId, framebufferId, 0, 0, &connId, 1, &modeCopy2);
        if (setRc != 0)
        {
            throw new InvalidOperationException($"Legacy drmModePageFlip (rc={flipRc}) and drmModeSetCrtc (rc={setRc}) both failed.");
        }
    }

    private void FlushDirtyFb(int fd, uint framebufferId)
    {
        var clip = new libdrm.drm_clip_rect
        {
            x1 = 0,
            y1 = 0,
            x2 = (ushort)Math.Min(Width, ushort.MaxValue),
            y2 = (ushort)Math.Min(Height, ushort.MaxValue),
        };

        // libdrm returns negative errno here. Only unsupported-operation errors are benign.
        int rc = libdrm.drmModeDirtyFB(fd, framebufferId, &clip, 1);
        ValidateDirtyFbResult(rc);
    }

    internal static void ValidateDirtyFbResult(int rc)
    {
        if (rc != 0 && rc != -38 && rc != -95)
        {
            throw new InvalidOperationException($"drmModeDirtyFB failed (rc={rc}).");
        }
    }

    private void WaitForPageFlip(int fd, nuint token, int timeoutMs)
    {
        var evctx = new libdrm.drmEventContext
        {
            version = 2,
            page_flip_handler = &OnPageFlipComplete,
        };

        long deadlineTicks = Environment.TickCount64 + timeoutMs;
        Span<EpollEvent> events = stackalloc EpollEvent[4];

        PageFlipEvents.Begin(token);
        try
        {
            while (!PageFlipEvents.IsCompleted)
            {
                long remainingMs = deadlineTicks - Environment.TickCount64;
                if (remainingMs <= 0)
                {
                    throw new TimeoutException("Timed out waiting for the DRM page flip.");
                }

                if (_epollFd is not null && _epollFd.TryBorrow(out var epLease))
                {
                    using (epLease)
                    {
                        var ts = KernelTimespec.FromTimeSpan(TimeSpan.FromMilliseconds(remainingMs));
                        var waitRes = Epoll.Wait(epLease.Fd, events, ts);
                        if (waitRes.IsError)
                        {
                            if (waitRes.Error == LinuxError.Interrupted)
                            {
                                continue;
                            }

                            throw new InvalidOperationException($"DRM epoll wait failed: {waitRes.Error}.");
                        }

                        if (waitRes.Value == 0)
                        {
                            throw new TimeoutException("Timed out waiting for the DRM page flip.");
                        }
                        for (int i = 0; i < waitRes.Value; i++)
                        {
                            if ((events[i].Events & (EpollEvents.Err | EpollEvents.Hup)) != 0)
                            {
                                throw new InvalidOperationException("The DRM event descriptor reported an error or hangup.");
                            }
                        }
                    }
                }
                else
                {
                    throw new InvalidOperationException("The DRM event poller is unavailable.");
                }

                if (libdrm.drmHandleEvent(fd, &evctx) != 0)
                {
                    throw new InvalidOperationException("drmHandleEvent failed while waiting for the DRM page flip.");
                }
            }
        }
        finally
        {
            PageFlipEvents.End();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnPageFlipComplete(int fd, uint sequence, uint tvSec, uint tvUsec, void* userData)
    {
        PageFlipEvents.Complete((nuint)userData);
    }

    // Called before scanout resources are destroyed, including when a swapchain borrows this output.
    // Keep master until after framebuffer/BO cleanup; only KmsOutput.Dispose drops it.
    internal bool RestoreCrtc()
    {
        if (!_modesetCommitted || !_device.TryBorrowFd(out var lease))
        {
            return true;
        }

        using (lease)
        {
            int rc = -1;
            if (_savedCrtc is { ModeValid: true } saved)
            {
                var mode = saved.Mode;
                fixed (uint* connectors = saved.ConnectorIds)
                {
                    rc = libdrm.drmModeSetCrtc(lease.RawFd, saved.CrtcId, saved.BufferId,
                        saved.X, saved.Y, connectors, saved.ConnectorIds.Length, &mode);
                }
            }

            if (rc != 0)
            {
                // Also restore an originally disabled CRTC, or safely detach if restoration fails.
                rc = libdrm.drmModeSetCrtc(lease.RawFd, _selection.Crtc.CrtcId, 0, 0, 0, null, 0, null);
            }
            if (rc != 0)
            {
                _presentationFailed = true;
                return false; // Do not short-circuit framebuffer, BO, blob or FD cleanup.
            }
            _modesetCommitted = false;
            _presentationFailed = false;
            return true;
        }
    }

    /// <summary>
    /// Restores the previous CRTC configuration (when saved), destroys the mode property blob,
    /// releases epoll resources, and optionally disposes the underlying <see cref="DrmDevice"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        bool restored = RestoreCrtc();
        _disposed = true;

        if (_device.TryBorrowFd(out var lease))
        {
            using (lease)
            {
                uint blobId = Interlocked.Exchange(ref _modeBlobId, 0);
                if (blobId != 0)
                {
                    _ = libdrm.drmModeDestroyPropertyBlob(lease.RawFd, blobId);
                }
            }
        }

        _epollFd?.Dispose();

        if (_ownsDevice)
        {
            _device.Dispose();
        }
        if (!restored)
        {
            throw new InvalidOperationException("CRTC restore and disable failed; output resources have been released.");
        }
    }
}