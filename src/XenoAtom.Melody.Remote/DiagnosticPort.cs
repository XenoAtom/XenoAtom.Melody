// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipes;
using System.Net.Sockets;

namespace XenoAtom.Melody.Remote;

/// <summary>
/// The diagnostic port of a service, on this PC: a named pipe on Windows, and a Unix socket elsewhere. Each connection of a tool gets its own one into the service, and both end together.
/// </summary>
/// <remarks>Whoever reaches the port can load code into the service, so only the user of this PC can.</remarks>
public sealed class DiagnosticPort : IAsyncDisposable
{
    private const UnixFileMode PrivateSocket = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly Func<CancellationToken, Task<Stream?>> _open;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _connections = [];
    private readonly string? _folder;
    private readonly Task _accepting;

    /// <summary>Opens the port.</summary>
    /// <param name="name">The name of the pipe on Windows.</param>
    /// <param name="open">Connects with the service. It gives <see langword="null"/> when that is not possible, and has told why.</param>
    /// <exception cref="MelodyDeviceException">The name is used already.</exception>
    internal DiagnosticPort(string name, Func<CancellationToken, Task<Stream?>> open)
    {
        _open = open;
        if (OperatingSystem.IsWindows())
        {
            Address = name;
            _accepting = AcceptAsync(CreateFirstPipe(name));
            return;
        }

        // Nobody else can enter this folder, so the socket is private from its first moment on. Its path has to be short: macOS allows 103 bytes.
        _folder = Directory.CreateTempSubdirectory("melody-").FullName;
        Address = Path.Combine(_folder, "diagnostics");
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(Address));
            File.SetUnixFileMode(Address, PrivateSocket);
            listener.Listen();
        }
        catch
        {
            listener.Dispose();
            Directory.Delete(_folder, recursive: true);
            throw;
        }
        _accepting = AcceptAsync(listener);
    }

    /// <summary>Gets the name of the pipe, or the path of the socket.</summary>
    public string Address { get; }

    /// <summary>Gets the value for the option <c>--diagnostic-port</c> of a tool.</summary>
    public string ToolOption => $"{Address},connect";

    /// <summary>Closes the port and all its connections.</summary>
    /// <returns>A task that ends when nothing of it is left.</returns>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Task[] connections;
        lock (_gate) connections = [.. _connections];
        await Task.WhenAll(connections).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (_folder is not null && Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static NamedPipeServerStream CreateFirstPipe(string name)
    {
        try
        {
            return CreatePipe(name, PipeOptions.FirstPipeInstance);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Without this check, the tools could reach a pipe that somebody else has created before.
            throw new MelodyDeviceException($"Another program on this PC has the name '{name}' of the diagnostic port: {exception.Message}", "Do not use that one. Try again: the next port has another name.", exception);
        }
    }

    private static NamedPipeServerStream CreatePipe(string name, PipeOptions options = PipeOptions.None) =>
        new(name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options | PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptAsync(NamedPipeServerStream pipe)
    {
        try
        {
            while (true)
            {
                bool isConnected = true;
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    isConnected = false; // The tool has left already.
                }
                NamedPipeServerStream current = pipe;
                pipe = CreatePipe(Address); // Before the end of the other one, so the name always belongs to this port.
                if (isConnected) Serve(current);
                else await current.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task AcceptAsync(Socket listener)
    {
        using (listener)
        {
            while (true) Serve(new NetworkStream(await listener.AcceptAsync(_stop.Token).ConfigureAwait(false), ownsSocket: true));
        }
    }

    private void Serve(Stream tool)
    {
        Task connection = ConnectAsync(tool);
        lock (_gate) _connections.Add(connection);
        _ = connection.ContinueWith(ended =>
        {
            lock (_gate) _connections.Remove(ended);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private async Task ConnectAsync(Stream tool)
    {
        await using (tool.ConfigureAwait(false))
        {
            if (await _open(_stop.Token).ConfigureAwait(false) is not { } service) return;
            Task copies;
            await using (service.ConfigureAwait(false))
            {
                Task toService = tool.CopyToAsync(service, CancellationToken.None), toTool = service.CopyToAsync(tool, CancellationToken.None);
                copies = Task.WhenAll(toService, toTool);
                Task end = Task.WhenAny(toService, toTool);
                await end.WaitAsync(_stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                // What one side has sent before its end is on its way already. The end of both streams also ends the other copy.
                await tool.DisposeAsync().ConfigureAwait(false);
            }
            await copies.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
