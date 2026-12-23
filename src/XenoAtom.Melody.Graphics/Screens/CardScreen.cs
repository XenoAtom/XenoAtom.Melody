// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.IO;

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
/// A monitor and what feeds it: a mode, a CRTC with its primary plane, and the pointer. Only the loop of the display uses it, and no call waits for the screen, except <see cref="SetPointer"/>.
/// </summary>
public sealed unsafe class CardScreen : IDisposable
{
    private const int Busy = -16;
    private const uint FlipComplete = 2;

    private readonly ScreenCard _card;
    private readonly KmsSelectionResult _output;
    private readonly uint _crtc;
    private uint _mode;
    private uint _modeOfBefore;
    private volatile bool _isOn;

    // For the pointer, which another thread sets. One of its buffers is on the screen, the card can read a second one until the next refresh, and the third one is free for the next picture.
    private readonly Lock _pointerGate = new();
    private readonly CardBuffer[] _pointerBuffers = [];
    private int _nextPointerBuffer;

    // Events of a process that had the descriptor before have other numbers.
    private ulong _flip = (ulong)Random.Shared.NextInt64(long.MaxValue / 2);

    private CardScreen(ScreenCard card, KmsSelectionResult output, libdrm.drmModeModeInfo mode)
    {
        _card = card;
        _output = output;
        _crtc = output.Crtc.CrtcId;
        double refresh = mode is { clock: > 0, htotal: > 0, vtotal: > 0 } ? mode.clock * 1000.0 / (mode.htotal * mode.vtotal) : mode.vrefresh;
        Info = new ScreenInfo(output.Connector.Name, output.Mode.Width, output.Mode.Height, Math.Round(refresh, 3));

        // Without a fence of its own, a commit would wait for whatever the app has put on the buffer.
        Formats = output.AtomicProperties!.SupportsInFence && card.GetSignaledFence() is not null ? output.PrimaryPlane.FormatsWithModifiers : DrmFormatModifierSet.Empty;

        using FdLease lease = card.Descriptor.Borrow();
        uint blob = 0;
        if (libdrm.drmModeCreatePropertyBlob(lease.RawFd, &mode, (nuint)sizeof(libdrm.drmModeModeInfo), &blob) != 0) throw new InvalidOperationException($"The card does not take the mode {output.Mode.Name}.");
        _mode = blob;
        _modeOfBefore = ReadValue(lease.RawFd, _crtc, (uint)libdrm.DRM_MODE_OBJECT_CRTC, output.AtomicProperties.CrtcModeId);

        // Without a picture, this hides the pointer that somebody has left, and it says whether there is one at all.
        if (DrmIoctl.SetCursor(lease.Fd, new DrmModeCursor2 { Changes = DrmCursorChanges.Picture, CrtcId = _crtc }).IsSuccess) _pointerBuffers = CreatePointerBuffers(card);
        HasPointer = _pointerBuffers.Length > 0;
    }

    /// <summary>Gets the name, the size and the speed of the screen.</summary>
    public ScreenInfo Info { get; }

    /// <summary>Gets the formats and layouts of images that it can read itself.</summary>
    public DrmFormatModifierSet Formats { get; }

    /// <summary>Gets whether the card draws the pointer over the picture. It does not do it anymore after it has refused one.</summary>
    public bool HasPointer { get; private set; }

    /// <summary>Gets the pointer that the card shows, or <see langword="null"/> without one.</summary>
    internal Pointer? Pointer { get; private set; }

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
        DrmModeSelector.SelectOutput(resources.Connectors, resources.Encoders, resources.Crtcs, resources.Planes);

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

    /// <summary>
    /// Shows the pointer, moves it, or gives it another picture. It costs no picture of the screen. The position, the picture and its hotspot change in one step, so the pointer never points at a wrong place.
    /// </summary>
    /// <remarks>
    /// <para>With some drivers it waits until the screen shows the picture of the last <see cref="Show"/>, which takes up to one refresh. So any thread can call it, and the loop of the display does not.</para>
    /// <para>There has to be one refresh between two pictures at least. Otherwise the card can still read the buffer in which the next one is drawn.</para>
    /// </remarks>
    /// <param name="pointer">The pointer, or <see langword="null"/> to hide it.</param>
    /// <returns><see langword="false"/> if the card does not draw the pointer. Then it has to be in the picture of the screen.</returns>
    internal bool SetPointer(Pointer? pointer)
    {
        lock (_pointerGate)
        {
            if (!HasPointer) return false;

            // A card can refuse everything for a screen that is off, which says nothing about the pointer.
            if (_mode == 0 || !_isOn) return true;

            var cursor = new DrmModeCursor2 { CrtcId = _crtc };
            if (pointer is not null) (cursor.Changes, cursor.X, cursor.Y) = (DrmCursorChanges.Position, pointer.Left, pointer.Top);
            if (pointer?.Picture != Pointer?.Picture)
            {
                cursor.Changes |= DrmCursorChanges.Picture;
                if (pointer?.Picture is { } picture)
                {
                    CardBuffer buffer = _pointerBuffers[_nextPointerBuffer];
                    _nextPointerBuffer = (_nextPointerBuffer + 1) % _pointerBuffers.Length;

                    // The kernel does not ask for the length of a line. For it, the lines of a cursor have no gap between them.
                    (int width, int height) = (buffer.Framebuffer.Width, buffer.Framebuffer.Height);
                    picture.CopyTo(MemoryMarshal.Cast<byte, uint>(buffer.Pixels)[..(width * height)], width);
                    (cursor.Handle, cursor.Width, cursor.Height) = (buffer.Framebuffer.Handle, (uint)width, (uint)height);
                    (cursor.HotspotX, cursor.HotspotY) = (picture.HotspotX, picture.HotspotY);
                }
            }
            if (cursor.Changes == 0) return true;

            using FdLease lease = _card.Descriptor.Borrow();
            if (DrmIoctl.SetCursor(lease.Fd, cursor).IsSuccess)
            {
                Pointer = pointer;
                return true;
            }

            // Without a new picture, the card has shown the pointer before, and the next movement can be a good one.
            if ((cursor.Changes & DrmCursorChanges.Picture) == 0) return true;
            HidePointer(lease.Fd);
            HasPointer = false;
            return false;
        }
    }

    /// <summary>Turns the screen off, for example when its monitor is gone.</summary>
    public void TurnOff()
    {
        using FdLease lease = _card.Descriptor.Borrow();
        lock (_pointerGate)
        {
            if (!_isOn) return;
            _isOn = false;

            // Some drivers do not turn off a screen that still has a pointer.
            HidePointer(lease.Fd);
        }

        libdrm.drmModeAtomicReqPtr request = libdrm.drmModeAtomicAlloc();
        KmsAtomicPropertyIds properties = _output.AtomicProperties;
        libdrm.drmModeAtomicAddProperty(request, _output.Connector.ConnectorId, properties.ConnectorCrtcId, 0);
        libdrm.drmModeAtomicAddProperty(request, _crtc, properties.CrtcActive, 0);
        libdrm.drmModeAtomicAddProperty(request, _crtc, properties.CrtcModeId, 0);
        libdrm.drmModeAtomicAddProperty(request, _output.PrimaryPlane.PlaneId, properties.PlaneFbId, 0);
        libdrm.drmModeAtomicAddProperty(request, _output.PrimaryPlane.PlaneId, properties.PlaneCrtcId, 0);
        libdrm.drmModeAtomicCommit(lease.RawFd, request, (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET, null);
        libdrm.drmModeAtomicFree(request);
    }

    /// <summary>Gives back what the screen has used. The picture stays until another one is shown or its framebuffer is disposed.</summary>
    public void Dispose()
    {
        lock (_pointerGate)
        {
            if (_mode == 0) return;

            // When the card is closed, everything in it has ended, but the buffers are still in the memory of this process.
            if (_card.Descriptor.TryBorrow(out FdLease lease))
            {
                HidePointer(lease.Fd);
                libdrm.drmModeDestroyPropertyBlob(lease.RawFd, _mode);
                lease.Dispose();
            }
            foreach (CardBuffer buffer in _pointerBuffers) buffer.Dispose();
            _mode = 0;
        }
    }

    private void HidePointer(BorrowedFd card)
    {
        if (Pointer is null) return;
        DrmIoctl.SetCursor(card, new DrmModeCursor2 { Changes = DrmCursorChanges.Picture, CrtcId = _crtc });
        Pointer = null;
    }

    /// <summary>Creates the buffers for the picture of the pointer. They have the size that the card tells, because it is the only one that each driver takes, and a virtual card ignores others.</summary>
    /// <returns>The buffers, or none when the card has no buffers for it or its pointer is too small.</returns>
    private static CardBuffer[] CreatePointerBuffers(ScreenCard card)
    {
        int width, height;
        using (FdLease lease = card.Descriptor.Borrow())
        {
            LinuxResult<ulong> maxWidth = DrmIoctl.GetCapability(lease.Fd, DrmCapability.CursorWidth), maxHeight = DrmIoctl.GetCapability(lease.Fd, DrmCapability.CursorHeight);
            if (maxWidth.IsError || maxHeight.IsError || maxWidth.Value is < CursorImage.MaxSize or > 1024 || maxHeight.Value is < CursorImage.MaxSize or > 1024) return [];
            (width, height) = ((int)maxWidth.Value, (int)maxHeight.Value);
        }

        var buffers = new List<CardBuffer>(3);
        try
        {
            while (buffers.Count < 3) buffers.Add(card.CreateCursorBuffer(width, height));
            return [.. buffers];
        }
        catch (LinuxException)
        {
            foreach (CardBuffer buffer in buffers) buffer.Dispose();
            return [];
        }
    }

    private int Commit(CardFramebuffer framebuffer, uint flags, OwnedFd? fence, ulong userData)
    {
        ObjectDisposedException.ThrowIf(_mode == 0, this);
        KmsAtomicPropertyIds properties = _output.AtomicProperties;
        uint plane = _output.PrimaryPlane.PlaneId;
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
