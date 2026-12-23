// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Tests;

/// <summary>The app that <see cref="AppTests"/> start in a process.</summary>
internal static class AppProgram
{
    /// <summary>The environment variable that makes this assembly an app, with what it does.</summary>
    internal const string Variable = "MELODY_TEST_APP";

    internal static async Task<int> RunAsync(string what)
    {
        await using MelodyClient melody = await MelodyClient.ConnectAsync();
        await UseStoreAsync(melody);
        switch (what)
        {
            case "end": return 0;
            case "fail": return 7;
            case "throw": throw new FormatException("the app has a fault");
            case "cancel": throw new OperationCanceledException("not by System");
            case "loop":
                await Task.Delay(Timeout.InfiniteTimeSpan, melody.Stopping);
                return 7;
            case "wait":
                await SaveAtTheEndAsync(melody);
                return 0;
            case "hang":
                Thread.Sleep(Timeout.Infinite);
                return 0;
            default: throw new ArgumentException(what);
        }
    }

    internal static async Task UseStoreAsync(MelodyClient melody)
    {
        IStore store = melody.Open<IStore>();
        await store.WriteAsync(await store.ReadAsync() + 1);
    }

    /// <summary>Waits until System wants the app to end. Its connections still work then.</summary>
    internal static async Task SaveAtTheEndAsync(MelodyClient melody)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, melody.Stopping);
        }
        catch (OperationCanceledException)
        {
            await melody.Open<IStore>().WriteAsync(1000);
        }
    }
}
