// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The diagnostics of .NET in this process, in the place of those of a service.</summary>
internal static class OwnDiagnostics
{
    /// <summary>Opens a connection, as System does it for a service.</summary>
    internal static async Task<OwnedFd> ConnectAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(Directory.EnumerateFiles(Path.GetTempPath(), $"dotnet-diagnostic-{Environment.ProcessId}-*-socket").MaxBy(File.GetLastWriteTimeUtc)!)); // An older process can have left one with the same number.
            return PairedMachine.CreateDescriptor(socket);
        }

        // On Windows it is a pipe, and the machine of a test needs a socket.
        var pipe = new NamedPipeClientStream(".", $"dotnet-diagnostic-{Environment.ProcessId}", PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync();
        (Socket one, Socket two) = await PairedMachine.CreateSocketPairAsync();
        _ = CopyAsync(pipe, new NetworkStream(one, ownsSocket: true));
        return PairedMachine.CreateDescriptor(two);

        static async Task CopyAsync(Stream pipe, Stream socket)
        {
            Task[] copies = [pipe.CopyToAsync(socket), socket.CopyToAsync(pipe)];
            await Task.WhenAny(copies);
            await pipe.DisposeAsync();
            await socket.DisposeAsync();
            await Task.WhenAll(copies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Uses a processor, in <see cref="Multiply"/>.</summary>
    internal static void Work(CancellationToken cancellationToken)
    {
        for (long value = 1; !cancellationToken.IsCancellationRequested;) value = Multiply(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Multiply(long value)
    {
        for (int i = 0; i < 1_000_000; i++) value = value * 31 + i;
        return value;
    }
}
