// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.ProbeService;

/// <summary>The probe without grants.</summary>
[MelodyService("test.probe")]
[ServiceLimits(MemoryMiB = 128)]
internal sealed class ProbeService(ServiceContext context) : IProbe
{
    public Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken) => Task.FromResult(ProbeActions.GetProcess());

    public Task<string> TryAsync(string action, string argument, CancellationToken cancellationToken) => ProbeActions.TryAsync(context.Loop, action, argument, cancellationToken);

    public Task FailAsync(string how, CancellationToken cancellationToken)
    {
        context.Log.Warn($"The probe is asked to fail: {how}");
        switch (how)
        {
            case "crash": Marshal.WriteByte(0, 1); break;
            case "throw": context.RunInBackground(static _ => throw new InvalidOperationException("The probe was asked to throw.")); break;
            case "exit": Environment.Exit(0); break;
#pragma warning disable MEL003 // This is what a bad service does.
            case "hang": new ManualResetEventSlim().Wait(CancellationToken.None); break;
#pragma warning restore MEL003
            case "memory":
                for (var blocks = new List<byte[]>(); ; blocks.Add(GC.AllocateUninitializedArray<byte>(1024 * 1024))) blocks.LastOrDefault()?.AsSpan().Fill(1);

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
