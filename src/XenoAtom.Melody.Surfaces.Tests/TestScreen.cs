// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Surfaces.Tests;

/// <summary>A machine with a <see cref="FakeDisplay"/> and an app that has a surface on it. At its end, the app must have done nothing wrong.</summary>
internal sealed class TestScreen : IAsyncDisposable
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private TestScreen(FakeDisplay display, TestMachine machine, MelodyClient melody, AppSurface surface)
    {
        Display = display;
        Machine = machine;
        Melody = melody;
        Surface = surface;
    }

    internal FakeDisplay Display { get; }

    internal TestMachine Machine { get; }

    internal MelodyClient Melody { get; }

    internal AppSurface Surface { get; }

    internal static async Task<TestScreen> StartAsync(FakeDisplay display)
    {
        TestMachine machine = await TestMachine.StartAsync(display);
        MelodyClient melody = await machine.ConnectAppAsync();
        return new TestScreen(display, machine, melody, await AppSurface.CreateAsync(melody, new SurfaceOptions("Test")).WaitAsync(Timeout));
    }

    public async ValueTask DisposeAsync()
    {
        await Surface.DisposeAsync();
        await Display.WaitForAsync(() => Display.OpenCount == 0);
        await Melody.DisposeAsync();
        await Machine.DisposeAsync();
        Assert.AreEqual("", Display.Faults);
    }
}
