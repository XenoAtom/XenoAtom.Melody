// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Graphics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DemoApp;
using XenoAtom.Melody.Surfaces;

[assembly: MelodyApp("melody.demo")]
[assembly: UseDevice("gpu", ReadWrite = true)]

await using MelodyClient melody = await MelodyClient.ConnectAsync();
await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Demo"));
using GraphicsDevice device = AppGraphics.CreateDevice(surface);
using var swapchain = new MelodySwapchain(device, surface);
using var cube = new Cube(swapchain);

bool isOpen = true;
while (isOpen)
{
    cube.Draw(); // Waits for the screen, draws, presents
    while (surface.TryReadEvent(out SurfaceEvent? e)) isOpen &= e is not ({ CloseRequested: true } or { Key: { Key: KeyNames.Escape, IsDown: true } });
}

SurfaceStatistics shown = surface.Statistics;
Console.WriteLine($"The screen has shown {shown.ImageCount} images, {shown.ImagesPerSecond:0.0} in a second, each one {shown.AverageDelay.TotalMilliseconds:0.0} ms after it was presented.");
