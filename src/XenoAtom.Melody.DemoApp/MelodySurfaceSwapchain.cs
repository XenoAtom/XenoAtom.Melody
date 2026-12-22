// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// A swapchain of XenoAtom.Graphics whose frames are read back as the tightly packed RGBA8 pixels of a Melody surface.
/// It needs no window system and no device access, so it works with a software Vulkan driver in the sandbox of an application.
/// </summary>
/// <remarks>A frame is complete when <see cref="Swapchain.Present"/> returns, so one image is enough.</remarks>
public sealed class MelodySurfaceSwapchain : Swapchain
{
    private Texture? _staging;

    /// <summary>
    /// Initializes a swapchain for surfaces of <paramref name="width"/> by <paramref name="height"/> pixels.
    /// </summary>
    /// <param name="device">The device that renders the frames.</param>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <exception cref="GraphicsException">The images cannot be created.</exception>
    public MelodySurfaceSwapchain(GraphicsDevice device, int width, int height) : base(device)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        Resize((uint)width, (uint)height);
    }

    /// <summary>Gets the pixels of the last presented frame, overwritten by the next one.</summary>
    public byte[] Pixels { get; private set; } = [];

    /// <inheritdoc />
    protected override void ResizeCore(uint width, uint height)
    {
        // Same memory order as DemoSurfacePattern.PixelFormat
        var description = TextureDescription.Texture2D(width, height, 1, 1, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.RenderTarget);
        _staging?.Dispose();
        _staging = Device.CreateTexture(description with { Usage = TextureUsage.Staging });
        Pixels = new byte[checked((int)(width * height * 4))];
        SetImages([new SwapchainImage(Device.CreateTexture(description))], PixelFormat.D32_Float_S8_UInt, null);
    }

    /// <inheritdoc />
    protected override SwapchainStatus AcquireCore(TimeSpan timeout, out SwapchainAcquisition acquisition)
    {
        acquisition = new SwapchainAcquisition(0);
        return SwapchainStatus.Success;
    }

    /// <inheritdoc />
    protected override void RecordPresentCore(int imageIndex) =>
        GetPresentCommandBuffer().CopyTexture(GetImage(imageIndex), _staging!);

    /// <inheritdoc />
    protected override unsafe SwapchainStatus PresentCore(int imageIndex, SubmissionToken submission)
    {
        submission.Wait();
        var mapped = Device.Map(_staging!, MapMode.Read);
        try
        {
            var rowBytes = (int)Width * 4;
            for (var y = 0; y < (int)Height; y++)
            {
                new ReadOnlySpan<byte>((byte*)mapped.Data + (nint)y * (nint)mapped.RowPitch, rowBytes).CopyTo(Pixels.AsSpan(y * rowBytes));
            }
        }
        finally
        {
            Device.Unmap(_staging!);
        }
        return SwapchainStatus.Success;
    }

    /// <inheritdoc />
    protected override void DisposeCore() => _staging?.Dispose();
}
