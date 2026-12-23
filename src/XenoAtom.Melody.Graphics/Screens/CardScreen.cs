// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Drm;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>What the card says when a screen shall show a picture.</summary>
public enum CommitResult
{
    /// <summary>The picture is on its way. <see cref="CardScreen.TryReadShown"/> says when the screen shows it.</summary>
    Done,

    /// <summary>The picture of before is still on its way. Try again after the next refresh.</summary>
    Busy,

    /// <summary>The card cannot show this picture.</summary>
    Refused,
}

/// <summary>
/// A monitor and what feeds it: a mode, a CRTC and its primary plane. No call waits for the screen. Only the loop of the display uses it.
/// </summary>
public sealed unsafe class CardScreen : IDisposable
{
    private const int Busy = -16;
    private const uint FlipComplete = 2;

    /// <summary>The size of the picture of the pointer, which every card can show.</summary>
    private const int PointerSize = 64;

    private readonly ScreenCard _card;
    private readonly KmsSelectionResult _output;
    private readonly uint _crtc;
    private uint _mode;
    private uint _modeOfBefore;
    private bool _isOn;
    private CardBuffer? _pointer;
    private bool _hasVisiblePointer;

    // Events of a process that had the descriptor before have other numbers.
    private ulong _flip = (ulong)Random.Shared.NextInt64(long.MaxValue / 2);

    private CardScreen(ScreenCard card, KmsSelectionResult output, libdrm.drmModeModeInfo mode)
    {
        _card = card;
        _output = output;
        _crtc = output.Crtc.CrtcId;
        double refresh = mode is { clock: > 0, htotal: > 0, vtotal: > 0 } ? mode.clock * 1000.0 / (mode.htotal * mode.vtotal) : mode.vrefresh;
        Info = new ScreenInfo(output.Connector.Name, output.Mode.Width, output.Mode.Height, Math.Round(refresh, 3));

        using FdLease lease = card.Descriptor.Borrow();
        uint blob = 0;
        if (libdrm.drmModeCreatePropertyBlob(lease.RawFd, &mode, (nuint)sizeof(libdrm.drmModeModeInfo), &blob) != 0) throw new InvalidOperationException($"The card does not take the mode {output.Mode.Name}.");
        _mode = blob;
        _modeOfBefore = ReadValue(lease.RawFd, _crtc, (uint)libdrm.DRM_MODE_OBJECT_CRTC, output.AtomicProperties!.CrtcModeId);

        // Without a picture, this hides the pointer that somebody has left, and it says whether there is one at all.
        HasPointer = libdrm.drmModeSetCursor2(lease.RawFd, _crtc, 0, 0, 0, 0, 0) == 0;

        // Without a fence of its own, a commit would wait for whatever the app has put on the buffer.
        Formats = output.AtomicProperties.SupportsInFence && card.Node.SupportsPrime ? output.PrimaryPlane!.FormatsWithModifiers : DrmFormatModifierSet.Empty;
    }

    /// <summary>Gets the name, the size and the speed of the screen.</summary>
    public ScreenInfo Info { get; }

    /// <summary>Gets the formats and layouts of images that it can read itself.</summary>
    public DrmFormatModifierSet Formats { get; }

    /// <summary>Gets whether the card draws the pointer over the picture.</summary>
    public bool HasPointer { get; }

    /// <summary>Gets whether a card has a monitor that it can drive.</summary>
    internal static bool HasMonitor(DrmResources resources) => SelectOutput(resources) is not null;

    /// <summary>Finds the monitor of a card.</summary>
    /// <param name="card">The card.</param>
    /// <param name="resources">What the card has, from <see cref="ScreenCard.ReadResources"/>.</param>
    /// <param name="current">The screen of now, which stays when nothing has changed.</param>
    /// <returns>The screen, which is <paramref name="current"/> when it is still the same, or <see langword="null"/> without a monitor.</returns>
    internal static CardScreen? Find(ScreenCard card, DrmResources resources, CardScreen? current = null)
    {
        if (SelectOutput(resources) is not { } output) return null;
        libdrm.drmModeModeInfo mode = resources.Modes[output.Connector.ConnectorId][output.Mode.ModeIndex];
        if (current is not null && current._card == card && current._output.Connector.ConnectorId == output.Connector.ConnectorId && current._output.Mode == output.Mode with { ModeIndex = current._output.Mode.ModeIndex })
            return current;
        return new CardScreen(card, output, mode);
    }

    private static KmsSelectionResult? SelectOutput(DrmResources resources) =>
        DrmModeSelector.SelectOutput(resources.Connectors, resources.Encoders, resources.Crtcs, resources.Planes, atomicCapEnabled: true) is { CanUseAtomic: true, PrimaryPlane: not null } output ? output : null;

    /// <summary>Gets whether another screen of the same card has the same connector and the same CRTC, so that its next picture replaces the one of this screen.</summary>
    internal bool HasSameOutput(CardScreen other) => (_crtc, _output.Connector.ConnectorId) == (other._crtc, other._output.Connector.ConnectorId);

    /// <summary>Asks the card whether the screen could show a picture, without showing it.</summary>
    /// <param name="framebuffer">The picture, which has the size of the screen.</param>
    /// <returns><see langword="true"/> if it could.</returns>
    public bool CanShow(CardFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        return Commit(framebuffer, (uint)libdrm.DRM_MODE_ATOMIC_TEST_ONLY, fence: null, userData: 0) == 0;
    }

    /// <summary>Shows a picture at the next refresh.</summary>
    /// <param name="framebuffer">The picture, which has the size of the screen. The fences on its buffer do not count: it has to be finished.</param>
    /// <returns>What the card says.</returns>
    public CommitResult Show(CardFramebuffer framebuffer)
    {
        ArgumentNullException.ThrowIfNull(framebuffer);
        int result = Commit(framebuffer, (uint)libdrm.DRM_MODE_ATOMIC_NONBLOCK | (uint)libdrm.DRM_MODE_PAGE_FLIP_EVENT, _card.GetSignaledFence(), _flip + 1);
        if (result != 0) return result == Busy ? CommitResult.Busy : CommitResult.Refused;
        _flip++;
        _isOn = true;
        return CommitResult.Done;
    }

    /// <summary>Reads the events of the card, after its descriptor has become readable.</summary>
    /// <param name="time">When the screen began to show the last picture, since the start of the kernel.</param>
    /// <returns><see langword="true"/> if the screen shows the picture of the last <see cref="Show"/>.</returns>
    public bool TryReadShown(out TimeSpan time)
    {
        time = default;
        bool isShown = false;
        Span<byte> buffer = stackalloc byte[1024];
        using FdLease lease = _card.Descriptor.Borrow();
        while (true)
        {
            LinuxResult<int> count = LinuxIO.Read(lease.Fd, buffer);
            if (count.IsError || count.Value == 0) break;
            for (ReadOnlySpan<byte> events = buffer[..count.Value]; events.Length >= sizeof(FlipEvent);)
            {
                FlipEvent item = MemoryMarshal.Read<FlipEvent>(events);
                if (item.Type == FlipComplete && item.UserData == _flip)
                {
                    isShown = true;
                    time = new TimeSpan(item.Seconds * TimeSpan.TicksPerSecond + item.Microseconds * TimeSpan.TicksPerMicrosecond);
                }
                if (item.Length < 8 || item.Length > events.Length) break;
                events = events[(int)item.Length..];
            }
        }

        // The mode of a process that had the descriptor before. It is not in use anymore.
        if (isShown && _modeOfBefore != 0)
        {
            libdrm.drmModeDestroyPropertyBlob(lease.RawFd, _modeOfBefore);
            _modeOfBefore = 0;
        }
        return isShown;
    }

    /// <summary>Moves the pointer, and makes it visible. It costs no picture.</summary>
    /// <param name="x">The position from the left in pixels.</param>
    /// <param name="y">The position from the top in pixels.</param>
    public void MovePointer(int x, int y)
    {
        if (!HasPointer) return;
        using FdLease lease = _card.Descriptor.Borrow();
        if (!_hasVisiblePointer)
        {
            if (_pointer is null)
            {
                _pointer = _card.CreateCursorBuffer(PointerSize);
                PointerPicture.Draw(_pointer.Pixels, _pointer.Stride);
            }
            libdrm.drmModeMoveCursor(lease.RawFd, _crtc, x, y);
            _hasVisiblePointer = libdrm.drmModeSetCursor2(lease.RawFd, _crtc, _pointer.Framebuffer.Handle, PointerSize, PointerSize, 0, 0) == 0;
        }
        libdrm.drmModeMoveCursor(lease.RawFd, _crtc, x, y);
    }

    /// <summary>Turns the screen off, for example when its monitor is gone.</summary>
    public void TurnOff()
    {
        if (!_isOn) return;
        _isOn = false;
        libdrm.drmModeAtomicReqPtr request = libdrm.drmModeAtomicAlloc();
        KmsAtomicPropertyIds properties = _output.AtomicProperties!;
        using FdLease lease = _card.Descriptor.Borrow();
        libdrm.drmModeAtomicAddProperty(request, _output.Connector.ConnectorId, properties.ConnectorCrtcId, 0);
        libdrm.drmModeAtomicAddProperty(request, _crtc, properties.CrtcActive, 0);
        libdrm.drmModeAtomicAddProperty(request, _crtc, properties.CrtcModeId, 0);
        libdrm.drmModeAtomicAddProperty(request, _output.PrimaryPlane!.PlaneId, properties.PlaneFbId, 0);
        libdrm.drmModeAtomicAddProperty(request, _output.PrimaryPlane.PlaneId, properties.PlaneCrtcId, 0);
        libdrm.drmModeAtomicCommit(lease.RawFd, request, (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET, null);
        libdrm.drmModeAtomicFree(request);
    }

    /// <summary>Gives back what the screen has used. The picture stays until another one is shown or its framebuffer is disposed.</summary>
    public void Dispose()
    {
        if (_mode == 0) return;
        using FdLease lease = _card.Descriptor.Borrow();
        if (_hasVisiblePointer) libdrm.drmModeSetCursor2(lease.RawFd, _crtc, 0, 0, 0, 0, 0);
        _pointer?.Dispose();
        libdrm.drmModeDestroyPropertyBlob(lease.RawFd, _mode);
        _mode = 0;
    }

    private int Commit(CardFramebuffer framebuffer, uint flags, OwnedFd? fence, ulong userData)
    {
        ObjectDisposedException.ThrowIf(_mode == 0, this);
        KmsAtomicPropertyIds properties = _output.AtomicProperties!;
        uint plane = _output.PrimaryPlane!.PlaneId;
        libdrm.drmModeAtomicReqPtr request = libdrm.drmModeAtomicAlloc();
        using FdLease lease = _card.Descriptor.Borrow();
        using FdLease fenceLease = fence is null ? default : fence.Borrow();
        try
        {
            if (!_isOn)
            {
                flags |= (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET;
                Add(request, _output.Connector.ConnectorId, properties.ConnectorCrtcId, _crtc);
                Add(request, _crtc, properties.CrtcActive, 1);
                Add(request, _crtc, properties.CrtcModeId, _mode);
            }
            Add(request, plane, properties.PlaneFbId, framebuffer.Id);
            Add(request, plane, properties.PlaneCrtcId, _crtc);
            Add(request, plane, properties.PlaneSrcX, 0);
            Add(request, plane, properties.PlaneSrcY, 0);
            Add(request, plane, properties.PlaneSrcW, (ulong)Info.Width << 16);
            Add(request, plane, properties.PlaneSrcH, (ulong)Info.Height << 16);
            Add(request, plane, properties.PlaneCrtcX, 0);
            Add(request, plane, properties.PlaneCrtcY, 0);
            Add(request, plane, properties.PlaneCrtcW, (ulong)Info.Width);
            Add(request, plane, properties.PlaneCrtcH, (ulong)Info.Height);
            if (fence is not null && properties.SupportsInFence) Add(request, plane, properties.PlaneInFenceFd, (ulong)fenceLease.RawFd);
            return libdrm.drmModeAtomicCommit(lease.RawFd, request, flags, (void*)(nuint)userData);
        }
        finally
        {
            libdrm.drmModeAtomicFree(request);
        }

        static void Add(libdrm.drmModeAtomicReqPtr request, uint item, uint property, ulong value)
        {
            if (libdrm.drmModeAtomicAddProperty(request, item, property, value) < 0) throw new OutOfMemoryException("libdrm has no memory for a commit.");
        }
    }

    private static uint ReadValue(int card, uint item, uint type, uint property)
    {
        libdrm.drmModeObjectProperties* properties = libdrm.drmModeObjectGetProperties(card, item, type);
        if (properties is null) return 0;
        try
        {
            int index = new ReadOnlySpan<uint>(properties->props, (int)properties->count_props).IndexOf(property);
            return index < 0 ? 0 : (uint)properties->prop_values[index];
        }
        finally
        {
            libdrm.drmModeFreeObjectProperties(properties);
        }
    }

    /// <summary><c>struct drm_event_vblank</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FlipEvent
    {
        public uint Type;
        public uint Length;
        public ulong UserData;
        public uint Seconds;
        public uint Microseconds;
        public uint Sequence;
        public uint Crtc;
    }
}
