// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Contracts;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>Takes pictures of the screen, as PNG files. The PC cannot ask the display itself: its picture is a descriptor, which never leaves the machine.</summary>
/// <param name="open">Opens a contract by its name and its major version.</param>
/// <remarks>Every thread can use it.</remarks>
internal sealed class ScreenPictures(Func<string, int, CancellationToken, Task<IJsonRpcTransport>> open)
{
    /// <summary>How long a picture waits at most until the screen does not change.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    /// <summary>One picture at a time: the largest ones need much of the memory of the service.</summary>
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>Takes a picture.</summary>
    /// <param name="surface">The number of a surface, or <see langword="null"/> for the screen.</param>
    /// <param name="quiet">How long the screen must not have changed before.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>The PNG file, and whether the screen was quiet. After <see cref="MaxWait"/> it takes the picture anyway.</returns>
    /// <exception cref="JsonRpcException">There is no such surface, no screen or no display.</exception>
    internal async Task<(byte[] Png, bool IsQuiet)> TakeAsync(int? surface, TimeSpan quiet, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var connection = new JsonRpcConnection(async token => await open("melody.display", 1, token).ConfigureAwait(false));
            await using (connection.ConfigureAwait(false))
            {
                connection.Start();
                IDisplay display = JsonRpcContract<IDisplay>.Info.CreateClient(connection);
                bool isQuiet = quiet == TimeSpan.Zero || await display.WaitUntilQuietAsync(quiet, MaxWait, cancellationToken).ConfigureAwait(false);
                CapturedImage image = await display.CaptureAsync(surface, cancellationToken).ConfigureAwait(false);
                using OwnedFd pixels = image.Pixels;
                return (await Task.Run(() => Encode(image), cancellationToken).ConfigureAwait(false), isQuiet);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    private static byte[] Encode(CapturedImage image)
    {
        using var writer = new PngWriter(image.Width, image.Height);
        byte[] line = new byte[image.Width * 4];
        for (int y = 0; y < image.Height; y++)
        {
            using (FdLease file = image.Pixels.Borrow())
            {
                if (LinuxIO.PRead(file.Fd, line, (long)y * image.Stride).ThrowIfError("read the picture") != line.Length) throw new InvalidDataException("The picture of the display ends too early.");
            }
            Span<byte> row = writer.Row;
            for (int source = 0, target = 0; source < line.Length; source += 4, target += 3) (row[target], row[target + 1], row[target + 2]) = (line[source + 2], line[source + 1], line[source]);
            writer.WriteRow();
        }
        return writer.Complete();
    }
}
