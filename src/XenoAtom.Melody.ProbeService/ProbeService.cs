// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.ProbeService;

/// <summary>The probe without grants, except to show something and to ask a person for other settings.</summary>
[MelodyService("test.probe")]
[ServiceLimits(MemoryMiB = 128)]
#pragma warning disable CS9113 // The library for surfaces opens the display. The SDK looks for the contracts of a service in its constructor.
internal sealed class ProbeService(ProbeSettings settings, ServiceContext context, IDisplay display, ISettings allSettings) : IProbe, IServiceStart
#pragma warning restore CS9113
{
    // A test writes another text of the same length into a copy of the assembly. So it has another version without a build.
    private static readonly string s_version = "The first version.";

    private ProbeSurface? _surface;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (s_version.Contains("wrong", StringComparison.Ordinal)) throw new InvalidOperationException("This version of the probe never starts.");
        if (settings.End == ProbeEnd.AtStart) throw new InvalidOperationException("The probe never starts with these settings.");
        if (settings.End == ProbeEnd.WhenReady) context.RunInBackground(EndSoonAsync);
        return Task.CompletedTask;

        static async Task EndSoonAsync(CancellationToken stopping)
        {
            await Task.Delay(1000, stopping);
            throw new InvalidOperationException("The probe ends with these settings.");
        }
    }

    public Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken) => Task.FromResult(ProbeActions.GetProcess());

    public Task<ProbeVersion> GetVersionAsync(CancellationToken cancellationToken) => Task.FromResult(new ProbeVersion(s_version, typeof(MelodyHost).Module.ModuleVersionId, settings.Label));

    public Task<string> TryAsync(string action, string argument, CancellationToken cancellationToken) => ProbeActions.TryAsync(context, action, argument, cancellationToken);

    public async IAsyncEnumerable<SettingsChange> AskAsync(string group, SettingEdit edit, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        SettingsState state = await allSettings.WatchAsync(group, cancellationToken).FirstAsync(cancellationToken);
        string id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        SettingProblem[] problems = await allSettings.ProposeAsync(new SettingsRequest(id, group, state.View, [edit], "The probe asks."), cancellationToken);
        if (problems.Length > 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problems[0].Text);
        await foreach (SettingsChange change in allSettings.WatchChangeAsync(id, cancellationToken)) yield return change;
    }

    public Task FailAsync(string how, CancellationToken cancellationToken)
    {
        context.Log.Warn($"The probe is asked to fail: {how}");
        switch (how)
        {
            case "crash": Marshal.WriteByte(0x7FFF_0000, 1); break; // At a lower address, it is an exception that can be caught.
            case "crash-native": Free(); break;
            case "throw": context.RunInBackground(static _ => throw new InvalidOperationException("The probe was asked to throw.")); break;
            case "throw-on-thread": new Thread(ThrowOnThread).UnsafeStart(); break; // Nobody catches it: neither the code around a service nor, with Start, that of .NET.
            case "exit": Environment.Exit(0); break;
#pragma warning disable MEL003 // This is what a bad service does.
            case "hang": new ManualResetEventSlim().Wait(CancellationToken.None); break;
#pragma warning restore MEL003
            case "memory": TakeMemory(); break;

            // On descriptor 3, where System listens
            case "nonsense": ProbeActions.SendToSystem("This is no JSON."); break;
            case "wrong-descriptor": using (OwnedFd file = OpenNull()) ProbeActions.SendToSystem(ProbeActions.CreateOpen("melody.services", 1), file); break;
            case "descriptors": SendDescriptors(); break;
            case "flood": Flood(); break;
            default: throw new ArgumentException($"The probe does not know '{how}'.", nameof(how));
        }
        return Task.CompletedTask;
    }

    public Task LogAsync(string text, int first, int count, CancellationToken cancellationToken)
    {
        for (int number = first; number < first + count; number++) context.Log.Info($"{text} {number}");
        return Task.CompletedTask;
    }

    public async Task ShowAsync(int color, CancellationToken cancellationToken)
    {
        _surface ??= await ProbeSurface.CreateAsync(context);
        await _surface.ShowAsync(color);
    }

    public Task SetCursorAsync(CursorShape shape, CancellationToken cancellationToken)
    {
        GetSurface().SetCursor(shape);
        return Task.CompletedTask;
    }

    public Task SetCursorImageAsync(CursorImage image, CancellationToken cancellationToken)
    {
        GetSurface().SetCursor(image);
        return Task.CompletedTask;
    }

    public async Task HideAsync(CancellationToken cancellationToken)
    {
        if (_surface is not { } surface) return;
        _surface = null;
        await surface.DisposeAsync();
    }

    public Task<SurfaceEvent[]> GetEventsAsync(CancellationToken cancellationToken) => Task.FromResult(_surface?.TakeEvents() ?? []);

    private ProbeSurface GetSurface() => _surface ?? throw new InvalidOperationException("The probe has no surface. ShowAsync creates it.");

    private static void ThrowOnThread() => throw new InvalidOperationException("The probe was asked to throw on a thread.");

    /// <summary>The C library ends the process at an address that it has never given out.</summary>
    private static unsafe void Free() => NativeMemory.Free((void*)0x1234567);

    /// <summary>Not on the heap of .NET, which has a limit of its own: beyond it, only the call would fail.</summary>
    private static unsafe void TakeMemory()
    {
        const int Size = 1024 * 1024;
        while (true) new Span<byte>(NativeMemory.Alloc(Size), Size).Fill(1);
    }

    private static OwnedFd OpenNull()
    {
        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, in how).ThrowIfError("open /dev/null");
    }

    /// <summary>Descriptors that nobody wants, with a method that does not exist.</summary>
    private static void SendDescriptors()
    {
        OwnedFd[] files = [.. Enumerable.Range(0, 200).Select(static _ => OpenNull())];
        for (int i = 0; i < 1000; i++) ProbeActions.SendToSystem("""{"jsonrpc":"2.0","method":"melody.system/nothing"}""", files);
        foreach (OwnedFd file in files) file.Dispose();
    }

    /// <summary>More connections than System can hold, and nobody reads why they are refused.</summary>
    private static void Flood()
    {
        var kept = new List<OwnedFd>();
        for (int i = 0; i < 20_000; i++)
        {
            if (!UnixSocket.SocketPair().TryGetValue(out (OwnedFd Own, OwnedFd Other) pair))
            {
                foreach (OwnedFd end in kept) end.Dispose();
                kept.Clear();
                continue;
            }
            using (pair.Other) ProbeActions.SendToSystem(ProbeActions.CreateOpen(i % 2 == 0 ? "melody.services" : "test.probe", 1), pair.Other);
            kept.Add(pair.Own);
        }
        foreach (OwnedFd end in kept) end.Dispose();
    }
}
