// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Screens;

/// <summary>
/// The open card. It makes framebuffers, which are what a screen shows, of its own buffers and of the images of apps. Only the loop of the display uses it, except for <see cref="ReadResources"/>.
/// </summary>
/// <remarks>
/// The kernel shows a framebuffer as long as one copy of the descriptor of the card is open. So the picture stays on the screen after a crash of the display when somebody else has a copy of <see cref="Descriptor"/>,
/// and the next process goes on with it.
/// </remarks>
public sealed unsafe class ScreenCard : IDisposable
{
    /// <summary>The flag of <c>drmModeAddFB2WithModifiers</c> that says that there are modifiers.</summary>
    private const uint HasModifiersFlag = 2;

    /// <summary><c>DRM_IOCTL_GEM_CLOSE</c>. Its argument is the handle and four empty bytes.</summary>
    private static readonly uint s_closeHandle = LinuxIoctl.IoW<ulong>((byte)'d', 0x09);

    /// <summary>The kernel numbers the handles of a file from 1, and takes the smallest free number. The display never has so many.</summary>
    private const uint LastHandle = 4096;

    // How many use each handle. The kernel gives the same handle when the same buffer is imported again, and one close would end it for all.
    private readonly Dictionary<uint, int> _handles = [];
    private readonly HashSet<uint> _framebuffers = [];
    private readonly bool _hasModifiers;
    private OwnedFd? _signaledFence;
    private bool _isDisposed;

    private ScreenCard(OwnedFd descriptor, DrmNodeInfo node, bool hasModifiers)
    {
        Descriptor = descriptor;
        Node = node;
        _hasModifiers = hasModifiers;
    }

    /// <summary>Gets the descriptor. It belongs to the card.</summary>
    public OwnedFd Descriptor { get; }

    /// <summary>Gets what is known of the device.</summary>
    public DrmNodeInfo Node { get; }

    /// <summary>Opens a card.</summary>
    /// <param name="node">The device.</param>
    /// <returns>The card.</returns>
    /// <exception cref="InvalidOperationException">The device cannot be used: it is gone, another process has it, or its driver is too old.</exception>
    public static ScreenCard Open(DrmNodeInfo node)
    {
        ArgumentNullException.ThrowIfNull(node);
        OpenHow how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking);
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(node.DevicePath), in how);
        return opened.IsError ? throw new InvalidOperationException($"The card '{node.DevicePath}' cannot be opened: {opened.Error}.") : Create(opened.Value, node);
    }

    /// <summary>Goes on with the card of another process.</summary>
    /// <param name="descriptor">The copy of its <see cref="Descriptor"/>. It belongs to the card from now on.</param>
    /// <param name="nodes">The devices of the machine.</param>
    /// <returns>The card, or <see langword="null"/> when it is not one of <paramref name="nodes"/> anymore. Then the descriptor is closed.</returns>
    /// <exception cref="InvalidOperationException">The card cannot be used.</exception>
    public static ScreenCard? Take(OwnedFd descriptor, IEnumerable<DrmNodeInfo> nodes)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(nodes);
        StatxBuffer state;
        using (FdLease lease = descriptor.Borrow())
        {
            if (LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out state).IsError) state = default;
        }

        DrmNodeInfo? node = nodes.FirstOrDefault(node => node.Kind == DrmNodeKind.Primary && node.DevMajor == state.RDevMajor && node.DevMinor == state.RDevMinor);
        if (node is not null) return Create(descriptor, node);
        descriptor.Dispose();
        return null;
    }

    /// <summary>Reads what the card has. It can take some time, because the kernel asks each monitor, so any thread can call it.</summary>
    /// <returns>The connectors and what can feed them.</returns>
    internal DrmResources ReadResources()
    {
        using FdLease lease = Descriptor.Borrow();
        return DrmResources.Read(lease.RawFd);
    }

    /// <summary>Makes a framebuffer of the image of an app, so that a screen can read it itself.</summary>
    /// <param name="image">The image, whose memory is a dma-buf.</param>
    /// <returns>The framebuffer, or <see langword="null"/> when the card does not take the image.</returns>
    public CardFramebuffer? TryAddFramebuffer(AppImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return TryAddFramebuffer(image.Buffer, image.Width, image.Height, image.Format, image.Modifier, image.Planes);
    }

    /// <summary>Makes a framebuffer of a picture that the GPU of the display draws.</summary>
    /// <param name="picture">The picture.</param>
    /// <returns>The framebuffer, or <see langword="null"/> when the card does not take the picture.</returns>
    public CardFramebuffer? TryAddFramebuffer(GpuPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        return TryAddFramebuffer(picture.Buffer, picture.Width, picture.Height, DrmPixelFormat.Xrgb8888, picture.Modifier, picture.Planes);
    }

    private CardFramebuffer? TryAddFramebuffer(OwnedFd memory, int width, int height, DrmPixelFormat format, ulong modifier, PlaneLayout[] planes)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        if (!_hasModifiers && modifier != DrmFormatModifiers.Linear) return null;
        using FdLease card = Descriptor.Borrow();
        using FdLease buffer = memory.Borrow();
        LinuxResult<uint> handle = DrmIoctl.ImportPrimeFd(card.Fd, buffer.Fd);
        if (handle.IsError) return null;
        AddHandle(handle.Value);
        return TryAddFramebuffer(handle.Value, width, height, DrmPixelFormatInfo.GetOpaque(format), modifier, planes);
    }

    /// <summary>Creates a buffer in which the CPU can write, and its framebuffer.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <returns>The buffer. It is black.</returns>
    /// <exception cref="LinuxException">The kernel has no memory for it.</exception>
    public CardBuffer CreateBuffer(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        using FdLease card = Descriptor.Borrow();
        DrmModeCreateDumb buffer = DrmIoctl.CreateDumbBuffer(card.Fd, (uint)width, (uint)height).ThrowIfError($"create a buffer of {width} x {height} pixels");
        AddHandle(buffer.Handle);
        CardFramebuffer framebuffer = TryAddFramebuffer(buffer.Handle, width, height, DrmPixelFormat.Xrgb8888, DrmFormatModifiers.Linear, [new PlaneLayout(0, buffer.Pitch)])
            ?? throw new InvalidOperationException($"The card does not show its own buffer of {width} x {height} pixels.");
        return Map(framebuffer, buffer);
    }

    /// <summary>Creates a buffer for the picture of the pointer.</summary>
    /// <param name="width">Its width in pixels.</param>
    /// <param name="height">Its height in pixels.</param>
    /// <returns>The buffer. It has no framebuffer, because the kernel makes one itself.</returns>
    /// <exception cref="LinuxException">The kernel has no memory for it.</exception>
    internal CardBuffer CreateCursorBuffer(int width, int height)
    {
        using FdLease card = Descriptor.Borrow();
        DrmModeCreateDumb buffer = DrmIoctl.CreateDumbBuffer(card.Fd, (uint)width, (uint)height).ThrowIfError("create the buffer of the pointer");
        AddHandle(buffer.Handle);
        return Map(new CardFramebuffer(this, 0, buffer.Handle, width, height), buffer);
    }

    /// <summary>Gets a fence that is signaled already.</summary>
    /// <remarks>
    /// An app can put an unfinished fence on its buffer at any time, and a commit would wait for it, with the screen of everybody. But the kernel ignores the fences of a buffer when a commit brings one itself.
    /// </remarks>
    /// <returns>The fence, or <see langword="null"/> when the card cannot make one. Then it must not show the images of apps itself.</returns>
    internal OwnedFd? GetSignaledFence()
    {
        if (_signaledFence is not null) return _signaledFence;
        using CardBuffer empty = CreateCursorBuffer(64, 64);
        using OwnedFd? shared = empty.TryShare();
        if (shared is null) return null;
        using FdLease lease = shared.Borrow();
        LinuxResult<OwnedFd> fence = DmaBuf.ExportSyncFile(lease.Fd, DmaBufSyncFlags.Read);
        return _signaledFence = fence.IsSuccess ? fence.Value : null;
    }

    /// <summary>
    /// Removes the framebuffers and the buffers that a process has left that had this descriptor before. Call it when the screen shows a picture of this process, because it goes black otherwise.
    /// </summary>
    /// <returns>How many framebuffers and buffers were removed.</returns>
    public (int Framebuffers, int Buffers) RemoveLeftovers()
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        using FdLease card = Descriptor.Borrow();
        int framebuffers = 0, buffers = 0;
        libdrm.drmModeRes* resources = libdrm.drmModeGetResources(card.RawFd);
        if (resources is not null)
        {
            foreach (uint framebuffer in new ReadOnlySpan<uint>(resources->fbs, resources->count_fbs))
            {
                if (!_framebuffers.Contains(framebuffer) && libdrm.drmModeRmFB(card.RawFd, framebuffer) == 0) framebuffers++;
            }
            libdrm.drmModeFreeResources(resources);
        }

        for (uint handle = 1; handle <= LastHandle; handle++)
        {
            if (!_handles.ContainsKey(handle) && LinuxIoctl.InvokeWrite(card.Fd, s_closeHandle, (ulong)handle).IsSuccess) buffers++;
        }
        return (framebuffers, buffers);
    }

    /// <summary>Closes the card, with its buffers and its framebuffers when nobody else has the descriptor.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _signaledFence?.Dispose();
        Descriptor.Dispose();
    }

    internal void Remove(uint framebuffer, uint handle)
    {
        // When the card is closed, everything in it has ended.
        if (_isDisposed) return;
        using FdLease card = Descriptor.Borrow();
        if (_framebuffers.Remove(framebuffer)) libdrm.drmModeRmFB(card.RawFd, framebuffer);
        if (--_handles[handle] > 0) return;
        _handles.Remove(handle);
        LinuxIoctl.InvokeWrite(card.Fd, s_closeHandle, (ulong)handle);
    }

    private static ScreenCard Create(OwnedFd descriptor, DrmNodeInfo node)
    {
        try
        {
            using FdLease lease = descriptor.Borrow();
            int card = lease.RawFd;
            if (libdrm.drmIsMaster(card) <= 0 && libdrm.drmSetMaster(card) != 0) throw new InvalidOperationException($"Another process shows its picture on the card '{node.DevicePath}'.");
            if (libdrm.drmSetClientCap(card, libdrm.DRM_CLIENT_CAP_UNIVERSAL_PLANES, 1) != 0 || libdrm.drmSetClientCap(card, libdrm.DRM_CLIENT_CAP_ATOMIC, 1) != 0)
                throw new InvalidOperationException($"The driver '{node.DriverName}' of the card '{node.DevicePath}' cannot change a screen in one step (atomic KMS).");

            ulong modifiers;
            bool hasModifiers = libdrm.drmGetCap(card, libdrm.DRM_CAP_ADDFB2_MODIFIERS, &modifiers) == 0 && modifiers != 0;
            return new ScreenCard(descriptor, node, hasModifiers);
        }
        catch
        {
            descriptor.Dispose();
            throw;
        }
    }

    private void AddHandle(uint handle) => _handles[handle] = _handles.GetValueOrDefault(handle) + 1;

    /// <summary>Makes a framebuffer of a handle that <see cref="AddHandle"/> has counted. When the card refuses it, the handle is given back.</summary>
    private CardFramebuffer? TryAddFramebuffer(uint handle, int width, int height, DrmPixelFormat format, ulong modifier, ReadOnlySpan<PlaneLayout> planes)
    {
        uint* handles = stackalloc uint[4];
        uint* strides = stackalloc uint[4];
        uint* offsets = stackalloc uint[4];
        ulong* modifiers = stackalloc ulong[4];
        for (int i = 0; i < 4; i++)
        {
            bool isUsed = i < planes.Length;
            (handles[i], strides[i], offsets[i], modifiers[i]) = isUsed ? (handle, planes[i].Stride, planes[i].Offset, modifier) : default;
        }

        uint id = 0;
        using FdLease card = Descriptor.Borrow();
        int result = _hasModifiers
            ? libdrm.drmModeAddFB2WithModifiers(card.RawFd, (uint)width, (uint)height, (uint)format, handles, strides, offsets, modifiers, &id, HasModifiersFlag)
            : libdrm.drmModeAddFB2(card.RawFd, (uint)width, (uint)height, (uint)format, handles, strides, offsets, &id, 0);
        if (result != 0)
        {
            Remove(0, handle);
            return null;
        }

        _framebuffers.Add(id);
        return new CardFramebuffer(this, id, handle, width, height);
    }

    private CardBuffer Map(CardFramebuffer framebuffer, in DrmModeCreateDumb buffer)
    {
        try
        {
            using FdLease card = Descriptor.Borrow();
            ulong offset = DrmIoctl.MapDumbBuffer(card.Fd, buffer.Handle).ThrowIfError("map a buffer of the card");
            MemoryMapping memory = LinuxIO.MapOwned(checked((nuint)buffer.Size), MemoryProtection.Read | MemoryProtection.Write, MemoryMapFlags.Shared, card.Fd, checked((long)offset)).ThrowIfError("map a buffer of the card");
            memory.AsSpan().Clear();
            return new CardBuffer(this, framebuffer, memory, checked((int)buffer.Pitch));
        }
        catch
        {
            framebuffer.Dispose();
            throw;
        }
    }
}
