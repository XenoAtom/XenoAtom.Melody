// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using XenoAtom.Interop;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Graphics.Tests;

/// <summary>The virtual screen of the kernel (<c>vkms</c>), which can be read back. It needs root on Melody's kernel, so everywhere else the test is inconclusive.</summary>
internal sealed unsafe class VirtualScreen : IDisposable
{
    private const ulong WritebackCapability = 5;
    private const uint WritebackConnector = 18;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    /// <summary>Opens the screen.</summary>
    /// <param name="descriptor">What another process has left.</param>
    internal VirtualScreen(OwnedFd? descriptor = null)
    {
        LoadDriver("vkms");
        Node = DrmNodeDiscovery.DiscoverNodes().Single(IsScreen);
        Card = descriptor is null ? ScreenCard.Open(Node) : ScreenCard.Take(descriptor, [Node])!;
        Screen = CardScreen.Find(Card, Card.ReadResources())!;
    }

    internal DrmNodeInfo Node { get; }

    internal ScreenCard Card { get; }

    internal CardScreen Screen { get; }

    internal int Width => Screen.Info.Width;

    internal int Height => Screen.Info.Height;

    internal static bool IsScreen(DrmNodeInfo node) => node is { DriverName: "vkms", Kind: DrmNodeKind.Primary, SupportsKms: true };

    /// <summary>Loads a driver that makes a virtual device.</summary>
    internal static void LoadDriver(string name)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT")) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");
        using Process modprobe = Process.Start("/sbin/modprobe", name);
        modprobe.WaitForExit();
        Assert.AreEqual(0, modprobe.ExitCode, name);
        Assert.IsTrue(SpinWait.SpinUntil(static () => Directory.Exists("/dev/dri"), s_timeout));
    }

    /// <summary>Shows a picture and waits until the screen shows it.</summary>
    /// <returns>When it did.</returns>
    internal TimeSpan Show(CardFramebuffer framebuffer)
    {
        Assert.AreEqual(CommitResult.Done, Screen.Show(framebuffer));
        return WaitUntilShown();
    }

    internal TimeSpan WaitUntilShown()
    {
        long start = Stopwatch.GetTimestamp();
        TimeSpan time;
        while (!Screen.TryReadShown(out time))
        {
            Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start), "The screen does not show the picture.");
            WaitUntilReadable(Card.Descriptor, s_timeout);
        }
        return time;
    }

    internal static bool WaitUntilReadable(OwnedFd descriptor, TimeSpan timeout)
    {
        using FdLease lease = descriptor.Borrow();
        Span<PollFd> items = [new PollFd { Fd = lease.RawFd, Events = PollEvents.In }];
        return Poll.Wait(items, timeout).ThrowIfError("poll") == 1;
    }

    /// <summary>Reads what is on the screen, with the pointer.</summary>
    /// <returns>The pixels, without what is in their unused byte.</returns>
    internal uint[] Read() => Read(Card, Width, Height);

    /// <summary>Reads what is on the screen of a card. Its owner can have the same open file, and must not look for monitors meanwhile: it would find another one, which is where this method copies the screen to.</summary>
    /// <remarks>Nobody may change the pointer meanwhile. The driver copies the screen at the next refresh, and forgets it when the pointer changes before. This copy and all later ones then never end.</remarks>
    internal static uint[] Read(ScreenCard screen, int width, int height)
    {
        using CardBuffer buffer = screen.CreateBuffer(width, height);
        using FdLease lease = screen.Descriptor.Borrow();
        int card = lease.RawFd;
        Assert.AreEqual(0, libdrm.drmSetClientCap(card, WritebackCapability, 1));
        libdrm.drmModeRes* resources = libdrm.drmModeGetResources(card);
        uint crtc = resources->crtcs[0];
        uint writeback = 0;
        foreach (uint id in new ReadOnlySpan<uint>(resources->connectors, resources->count_connectors))
        {
            libdrm.drmModeConnector* connector = libdrm.drmModeGetConnectorCurrent(card, id);
            if ((uint)connector->connector_type == WritebackConnector) writeback = id;
            libdrm.drmModeFreeConnector(connector);
        }
        libdrm.drmModeFreeResources(resources);
        Assert.AreNotEqual(0u, writeback);

        Dictionary<string, uint> properties = DrmResources.ReadObjectProperties(card, writeback, (uint)libdrm.DRM_MODE_OBJECT_CONNECTOR);
        int fence = -1;
        Commit(crtc, buffer.Framebuffer.Id, (ulong)(nuint)(&fence));
        using (var copied = new OwnedFd(fence)) Assert.IsTrue(WaitUntilReadable(copied, s_timeout), "The screen was not copied.");
        var pixels = new uint[width * height];
        for (int y = 0; y < height; y++) MemoryMarshal.Cast<byte, uint>(buffer.Pixels.Slice(y * buffer.Stride, width * 4)).CopyTo(pixels.AsSpan(y * width));
        for (int i = 0; i < pixels.Length; i++) pixels[i] &= 0xFFFFFF;
        Commit(0, 0, 0);
        Assert.AreEqual(0, libdrm.drmSetClientCap(card, WritebackCapability, 0));
        return pixels;

        void Commit(uint crtc, uint framebuffer, ulong fence)
        {
            libdrm.drmModeAtomicReqPtr request = libdrm.drmModeAtomicAlloc();
            libdrm.drmModeAtomicAddProperty(request, writeback, properties["CRTC_ID"], crtc);
            libdrm.drmModeAtomicAddProperty(request, writeback, properties["WRITEBACK_FB_ID"], framebuffer);
            libdrm.drmModeAtomicAddProperty(request, writeback, properties["WRITEBACK_OUT_FENCE_PTR"], fence);
            Assert.AreEqual(0, libdrm.drmModeAtomicCommit(card, request, (uint)libdrm.DRM_MODE_ATOMIC_ALLOW_MODESET, null));
            libdrm.drmModeAtomicFree(request);
        }
    }

    public void Dispose()
    {
        Screen.TurnOff();
        Screen.Dispose();
        Card.Dispose();
    }
}
