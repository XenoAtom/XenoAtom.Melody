// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Graphics.Drm;
using XenoAtom.Melody.Graphics.Screens;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.DisplayService;

/// <summary>The cards of the kernel (<c>/dev/dri</c>), and its descriptors.</summary>
/// <param name="context">The service.</param>
/// <param name="isSoftwareGpuAllowed">Whether the display also draws with a driver that uses the CPU. Only tests do it, because a copy is faster.</param>
internal sealed class DrmMachine(ServiceContext context, DisplaySettings settings, bool isSoftwareGpuAllowed = false) : DisplayMachine
{
    /// <summary>Gets or sets how long the GPU of the display can need for one image. A good one needs less than a refresh.</summary>
    internal TimeSpan DrawTimeout { get; set; } = TimeSpan.FromSeconds(2);

    internal bool IsSoftwareGpuAllowed => isSoftwareGpuAllowed;

    internal override BufferInfo Inspect(OwnedFd buffer, ImageMemory memory) => BufferInspector.Inspect(buffer, memory);

    internal override async ValueTask WaitUntilFinishedAsync(AppImage image, OwnedFd? rendered, CancellationToken cancellationToken)
    {
        if (rendered is not null)
        {
            // Something else could stay unreadable for ever, or become readable at once.
            if (!BufferInspector.IsFence(rendered)) throw new InvalidOperationException("The descriptor that comes with an image has to be a sync file.");
            await WaitUntilReadableAsync(rendered, cancellationToken);
        }
        if (image.Memory != ImageMemory.DmaBuf) return;

        // The GPU of the display would wait for a fence on the buffer that the app does not mention, with the pictures of everybody.
        using OwnedFd writers = BufferInspector.GetFence(image);
        await WaitUntilReadableAsync(writers, cancellationToken);
    }

    internal override async Task<DisplayCard?> FindCardAsync(DisplayCard? current, OwnedFd? kept)
    {
        IReadOnlyList<DrmNodeInfo> nodes;
        try
        {
            nodes = await Task.Run(static () => DrmNodeDiscovery.DiscoverNodes());
        }
        catch
        {
            kept?.Dispose();
            throw;
        }

        var card = (DrmCard?)current;
        if (kept is not null)
        {
            card = await TryOpenAsync(() => ScreenCard.Take(kept, nodes));
            if (card is null) context.Log.Warn("The card of the process before is gone.");
        }
        if (card is not null && !nodes.Any(card.IsAt)) card = null;
        if (card is not null && await card.LookAsync()) return card;

        // The card has no monitor, so another one is better if it has one.
        DrmCard? fallback = null;
        foreach (DrmNodeInfo node in nodes)
        {
            if (node is not { Kind: DrmNodeKind.Primary, SupportsKms: true } || card?.IsAt(node) == true) continue;
            if (await TryOpenAsync(() => ScreenCard.Open(node)) is not { } other) continue;
            if (await other.LookAsync())
            {
                fallback?.Dispose();
                if (card != current) card?.Dispose();
                return other;
            }
            if (card is null && fallback is null) fallback = other;
            else other.Dispose();
        }
        return card ?? fallback;
    }

    internal override OwnedFd CreateFile(string text)
    {
        OwnedFd file = MemFd.Create("display"u8, MemFdFlags.CloExec).ThrowIfError("create a memory file");
        using FdLease lease = file.Borrow();
        LinuxIO.PWrite(lease.Fd, Encoding.UTF8.GetBytes(text), 0).ThrowIfError("write a memory file");
        return file;
    }

    internal override string ReadFile(OwnedFd file)
    {
        var text = new byte[4096];
        using FdLease lease = file.Borrow();
        int count = LinuxIO.PRead(lease.Fd, text, 0).ThrowIfError("read a memory file");
        return Encoding.UTF8.GetString(text, 0, count);
    }

    internal override KeptPosition OpenPosition(OwnedFd? kept) => MemoryPosition.Open(kept);

    private async ValueTask WaitUntilReadableAsync(OwnedFd fence, CancellationToken cancellationToken)
    {
        using (FdLease lease = fence.Borrow())
        {
            // Most images are finished when they arrive.
            Span<PollFd> items = [new PollFd(lease.Fd, PollEvents.In)];
            if (Poll.Wait(items, TimeSpan.Zero) is { IsSuccess: true, Value: 1 }) return;
        }
        using LoopWatch watch = context.Loop.Watch(fence);
        await watch.WaitAsync(EpollEvents.In, cancellationToken);
    }

    private async Task<DrmCard?> TryOpenAsync(Func<ScreenCard?> open)
    {
        try
        {
            return await Task.Run(open) is { } card ? new DrmCard(context, this, card, onlyCopies: !settings.UseGpu) : null;
        }
        catch (InvalidOperationException exception)
        {
            context.Log.Warn(exception.Message);
            return null;
        }
    }
}
