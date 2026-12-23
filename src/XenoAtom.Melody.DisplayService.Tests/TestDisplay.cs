// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Graphics.Surfaces;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.TimeService.Tests;

namespace XenoAtom.Melody.DisplayService.Tests;

/// <summary>The service with a card, keyboards and a clock of the test.</summary>
internal sealed class TestDisplay : IAsyncDisposable
{
    /// <summary>The screen of the tests.</summary>
    internal static readonly ScreenInfo Screen = new("Virtual-1", 640, 480, 60);

    /// <summary>Gets or sets the card that the service finds next.</summary>
    internal FakeCard? Card { get; set; } = new(Screen);

    /// <summary>Gets or sets whether the service got the card that the process before has kept.</summary>
    internal bool HasKept { get; set; }

    /// <summary>Gets or sets what says when an image is finished.</summary>
    internal Func<AppImage, Task> WaitUntilFinished { get; set; } = static _ => Task.CompletedTask;

    internal FakeInput Input { get; } = new();

    internal FakeDevices Devices { get; } = new();

    internal FakeTimeProvider Time { get; private init; } = null!;

    /// <summary>Gets the clock of the service, which knows for what it waits.</summary>
    internal ServiceClock Clock { get; private init; } = null!;

    /// <summary>Gets the lines of the log.</summary>
    internal ConcurrentQueue<string> Log { get; } = [];

    internal TestMachine Machine { get; private set; } = null!;

    internal static async Task<TestDisplay> StartAsync(FakeCard? card)
    {
        var time = new FakeTimeProvider();
        var display = new TestDisplay { Card = card, Time = time, Clock = new ServiceClock(time) };
        display.Machine = await TestMachine.StartAsync(
            new TestMachineOptions { Provide = [display.Input, display.Devices], Time = display.Clock, Output = display.Log.Enqueue },
            context => DisplayService.Create(context, context.Melody.Open<IInput>(), context.Melody.Open<IDevices>(), new FakeMachine(context, display)));
        return display;
    }

    internal static Task<TestDisplay> StartAsync() => StartAsync(new FakeCard(Screen));

    internal Task<TestSurface> CreateSurfaceAsync(uint user, bool isReading = true) => TestSurface.CreateAsync(Machine, user, isReading);

    /// <summary>Creates a surface and shows its first image, so it is in front.</summary>
    internal async Task<TestSurface> ShowSurfaceAsync(uint user)
    {
        TestSurface surface = await CreateSurfaceAsync(user);
        await surface.ShowAsync();
        return surface;
    }

    /// <summary>Moves the clock, as soon as the service waits for a time of this length.</summary>
    internal async Task AdvanceAsync(TimeSpan time)
    {
        await WaitUntilAsync(() => Clock.IsWaiting(time));
        Time.Advance(time);
    }

    internal static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string>? getState = null)
    {
        long start = Stopwatch.GetTimestamp();
        while (!await condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TestSurface.Timeout) Assert.Fail($"It did not happen in {TestSurface.Timeout.TotalSeconds} seconds. {getState?.Invoke()}");
            await Task.Delay(1);
        }
    }

    /// <summary>Opens the display as somebody who can see everything.</summary>
    internal IDisplay OpenForCapture() => TestSurface.Open(Machine, 0, "melody.display/capture");

    public ValueTask DisposeAsync() => Machine.DisposeAsync();
}
