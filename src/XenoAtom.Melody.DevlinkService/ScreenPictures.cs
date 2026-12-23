// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipelines;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>Takes pictures of the screen, as PNG files. The PC cannot ask the display itself: its picture is a descriptor, which never leaves the machine.</summary>
/// <param name="open">Opens a contract by its name and its major version.</param>
/// <remarks>Every thread can use it.</remarks>
internal sealed class ScreenPictures(Func<string, int, CancellationToken, Task<IJsonRpcTransport>> open)
{
    /// <summary>How long a picture waits at most until the screen does not change.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    /// <summary>One picture at a time, until it is sent. Otherwise, some slow connections could hold a large memory file each.</summary>
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>Takes a picture. The next one waits until the caller disposes this one.</summary>
    /// <param name="surface">The number of a surface, or <see langword="null"/> for the screen.</param>
    /// <param name="quiet">How long the screen must not have changed before.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>The picture. After <see cref="MaxWait"/> it takes it anyway.</returns>
    /// <exception cref="JsonRpcException">There is no such surface, no screen or no display.</exception>
    internal async Task<ScreenPicture> TakeAsync(int? surface, TimeSpan quiet, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        CapturedImage? image = null;
        try
        {
            bool isQuiet;
            var connection = new JsonRpcConnection(async token => await open("melody.display", 1, token).ConfigureAwait(false));
            await using (connection.ConfigureAwait(false))
            {
                connection.Start();
                IDisplay display = JsonRpcContract<IDisplay>.Info.CreateClient(connection);
                isQuiet = quiet == TimeSpan.Zero || await display.WaitUntilQuietAsync(quiet, MaxWait, cancellationToken).ConfigureAwait(false);
                image = await display.CaptureAsync(surface, cancellationToken).ConfigureAwait(false);
            }
            return new ScreenPicture(image, isQuiet, _turn);
        }
        catch
        {
            image?.Pixels.Dispose();
            _turn.Release();
            throw;
        }
    }
}

/// <summary>A picture of the screen.</summary>
/// <param name="image">Its pixels, which it owns.</param>
/// <param name="isQuiet">Whether the screen was quiet.</param>
/// <param name="turn">What it releases at its end.</param>
internal sealed class ScreenPicture(CapturedImage image, bool isQuiet, SemaphoreSlim turn) : IDisposable
{
    internal bool IsQuiet => isQuiet;

    /// <summary>Writes the picture as a PNG file. Only a small part of it is in memory at a time, so a slow reader costs nothing.</summary>
    /// <param name="output">Where to write it. When nobody reads it any more, the rest is left out.</param>
    /// <param name="cancellationToken">Ends it.</param>
    internal async Task WriteAsync(PipeWriter output, CancellationToken cancellationToken)
    {
        using var writer = new PngWriter(output, image.Width, image.Height);
        byte[] line = new byte[image.Width * 4];
        for (int y = 0; y < image.Height; y++)
        {
            using (FdLease file = image.Pixels.Borrow())
            {
                if (LinuxIO.PRead(file.Fd, line, (long)y * image.Stride).ThrowIfError("read the picture") != line.Length) throw new InvalidDataException("The picture of the display ends too early.");
            }
            Convert(line, writer.Row);
            if (writer.WriteRow() && (await output.FlushAsync(cancellationToken).ConfigureAwait(false)).IsCompleted) return;
        }
        writer.Complete();
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        image.Pixels.Dispose();
        turn.Release();
    }

    private static void Convert(ReadOnlySpan<byte> line, Span<byte> row)
    {
        for (int source = 0, target = 0; source < line.Length; source += 4, target += 3) (row[target], row[target + 1], row[target + 2]) = (line[source + 2], line[source + 1], line[source]);
    }
}
