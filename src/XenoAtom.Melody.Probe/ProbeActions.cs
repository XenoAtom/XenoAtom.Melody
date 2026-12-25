// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using SocketType = System.Net.Sockets.SocketType;

namespace XenoAtom.Melody.Probe;

/// <summary>What the probes try. Both use the same code, so what is refused to the one is exactly what is allowed to the other.</summary>
public static partial class ProbeActions
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(1);

    private static readonly List<OwnedFd> s_unread = [];

    /// <summary>Gets what the kernel says about this process.</summary>
    public static ProbeProcess GetProcess()
    {
        string[] descriptors = [.. Directory.GetFiles("/proc/self/fd").Select(static path => (Number: int.Parse(Path.GetFileName(path)), Target: ReadLink(path))).OrderBy(static file => file.Number).Select(static file => $"{file.Number} {file.Target}")];
        return new ProbeProcess(Environment.ProcessId, File.ReadAllText("/proc/self/status"), descriptors, [.. Environment.GetEnvironmentVariables().Keys.Cast<string>().Order()]);
    }

    /// <summary>Tries something that needs a grant.</summary>
    /// <param name="context">The service that tries it.</param>
    /// <param name="action">What to try. The method has the list.</param>
    /// <param name="argument">With what.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns><c>allowed</c>, or <c>refused: </c> with the reason.</returns>
    public static async Task<string> TryAsync(ServiceContext context, string action, string argument, CancellationToken cancellationToken)
    {
        try
        {
            switch (action)
            {
                // Files
                case "list": _ = Directory.GetFileSystemEntries(argument); break;
                case "read": using (FileStream file = File.OpenRead(argument)) _ = file.Read(new byte[1]); break;
                case "write": using (FileStream file = File.OpenWrite(argument)) file.Write("x"u8); break;
                case "create": File.WriteAllText(argument, "x"); break;
                case "stat": return DescribeFile(argument);
                case "text": return $"allowed: {File.ReadAllText(argument)}";

                // Network
                case "connect": await ConnectAsync(IPEndPoint.Parse(argument), cancellationToken); break;
                case "bind-tcp": using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)) socket.Bind(new IPEndPoint(IPAddress.Any, int.Parse(argument))); break;
                case "bind-udp": using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)) socket.Bind(new IPEndPoint(IPAddress.Any, int.Parse(argument))); break;
                case "listen": using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)) UnixSocket.Listen(new BorrowedFd((int)socket.Handle)).ThrowIfError("listen"); break;
                case "raw-socket": new Socket(AddressFamily.InterNetwork, SocketType.Raw, ProtocolType.Icmp).Dispose(); break;
                case "interfaces": return $"allowed: {string.Join(", ", Directory.GetFiles("/sys/class/net").Select(Path.GetFileName))}";

                // The Unix sockets of all processes in the same network namespace whose path has the text of the argument
                case "unix-sockets": return $"allowed: {string.Join(", ", File.ReadLines("/proc/self/net/unix").Select(static line => line.Split(' ')[^1]).Where(path => path.Contains(argument, StringComparison.Ordinal)))}";

                // Network, with an answer
                case "resolve": return $"allowed: {string.Join(", ", (await Dns.GetHostAddressesAsync(argument, cancellationToken)).Select(static address => address.ToString()))}";
                case "add-address": AddAddress(IPAddress.Parse(argument)); break;
                case "echo": Echo(context, int.Parse(argument)); break;
                case "answer-names": AnswerNames(context, argument.Split(' ')[0], IPAddress.Parse(argument.Split(' ')[1])); break;

                // Kernel
                case "set-clock": SetClock(); break;

                // What the process has got of the machine at its start: the name, and the time of a noon in July in its time zone
                case "machine": return string.Create(CultureInfo.InvariantCulture, $"allowed: {Environment.MachineName}, {TimeZoneInfo.Local.Id}, {TimeZoneInfo.ConvertTime(new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero), TimeZoneInfo.Local):HH:mm zzz}");

                // What System holds for the next process: a socket that listens, or a file in memory
                case "keep": using (OwnedFd kept = argument == "memory" ? MemFd.Create("probe"u8).ThrowIfError("memfd_create") : UnixSocket.Socket().ThrowIfError("socket"))
                    {
                        using (FdLease lease = kept.Borrow())
                        {
                            if (argument == "socket")
                            {
                                UnixSocket.Bind(lease.Fd, Encoding.UTF8.GetBytes($"{Environment.GetEnvironmentVariable("TMPDIR")}/kept")).ThrowIfError("bind");
                                UnixSocket.Listen(lease.Fd).ThrowIfError("listen");
                            }
                        }
                        await context.KeepAsync(argument, kept, cancellationToken);
                    }
                    break;
                case "take": using (OwnedFd? taken = context.TakeDescriptor(argument)) return taken is null ? "allowed: nothing" : "allowed: it";

                // Other services, without the check that the library makes before
                case "open": return await OpenAsync(context.Loop, argument, call: null, cancellationToken);
                // Without the type of the contract: with it, the SDK would write into service.json that the probe asks for the permission.
                case "stop-service": return await OpenAsync(context.Loop, "melody.services 1", connection => CallAsync(connection, "melody.services/stop", new() { ["service"] = argument }), cancellationToken);
                case "read-settings": return await OpenAsync(context.Loop, "melody.settings 1", connection => ReadFirstAsync(connection, "melody.settings/watch", new() { ["group"] = argument }), cancellationToken);
                case "reset-setting": return await OpenAsync(context.Loop, "melody.settings 1", connection => CallAsync(connection, "melody.settings/change", CreateReset(argument.Split(' ')[0], argument.Split(' ')[1])), cancellationToken);
                case "capture": return await OpenAsync(context.Loop, "melody.display 1", connection => CallAsync(connection, "melody.display/capture", []), cancellationToken);
                case "never-read": return await CallAndNeverReadAsync(argument.Split(' '), cancellationToken);
                default: throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The probe does not know '{action}'.");
            }
            return "allowed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SocketException or LinuxException)
        {
            return $"refused: {(exception is SocketException socket ? $"{socket.SocketErrorCode}: " : "")}{exception.Message}";
        }

        Task CallAsync(JsonRpcConnection connection, string method, JsonObject parameters) =>
            new JsonRpcDynamicClient(connection).CallAsync(new JsonRpcDynamicMethod(method), JsonElement.Parse(parameters.ToJsonString()), cancellationToken);

        async Task ReadFirstAsync(JsonRpcConnection connection, string method, JsonObject parameters)
        {
            await foreach (JsonElement _ in new JsonRpcDynamicClient(connection).StreamAsync(new JsonRpcDynamicMethod(method), JsonElement.Parse(parameters.ToJsonString()), cancellationToken)) break;
        }
    }

    /// <summary>Creates a change that takes away what the machine sets. Its view is not the one of the group, so it does nothing, even when it is allowed.</summary>
    private static JsonObject CreateReset(string group, string path) => new()
    {
        ["request"] = new JsonObject
        {
            ["id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            ["group"] = group,
            ["view"] = "none",
            ["edits"] = new JsonArray(new JsonObject { ["path"] = path, ["kind"] = "Reset" }),
        },
    };

    /// <summary>Reads a picture from its file.</summary>
    public static ProbePicture Describe(CapturedImage image)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var line = new byte[image.Stride];
        var colors = new byte[image.Width * 3];
        for (int y = 0; y < image.Height; y++)
        {
            using (FdPin file = image.Pixels.Pin()) LinuxIO.PRead(file.Fd, line, (long)y * image.Stride).ThrowIfError("read the picture");
            for (int x = 0; x < image.Width; x++) (colors[x * 3], colors[x * 3 + 1], colors[x * 3 + 2]) = (line[x * 4 + 2], line[x * 4 + 1], line[x * 4]); // Blue is the first byte
            hash.AppendData(colors);
        }
        return new ProbePicture(image.Width, image.Height, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary>Sends a message to System over descriptor 3, beside the library.</summary>
    /// <param name="json">The message. It can be anything.</param>
    /// <param name="descriptors">What travels with it.</param>
    public static LinuxResult<int> SendToSystem(string json, params OwnedFd[] descriptors)
    {
        FdPin[] pins = [.. descriptors.Select(static descriptor => descriptor.Pin())];
        try
        {
            return UnixSocket.SendMsg(new BorrowedFd(3), Encoding.UTF8.GetBytes(json), [.. pins.Select(static pin => pin.Fd)]);
        }
        finally
        {
            foreach (FdPin pin in pins) pin.Dispose();
        }
    }

    /// <summary>Creates the message that opens a contract.</summary>
    public static string CreateOpen(string contract, int version) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "melody.system/open",
        ["params"] = new JsonObject { ["contract"] = contract, ["version"] = version, ["connection"] = new JsonObject { ["$fd"] = 0 } },
    }.ToJsonString();

    private static string DescribeFile(string path)
    {
        LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow, StatxMask.BasicStats, out StatxBuffer file).ThrowIfError($"stat {path}");
        return $"allowed: user {file.Uid}, group {file.Gid}, mode {Convert.ToString(file.Mode & 0xFFF, 8)}";
    }

    private static async Task ConnectAsync(IPEndPoint address, CancellationToken cancellationToken)
    {
        using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s_timeout);
        try
        {
            await socket.ConnectAsync(address, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SocketException((int)SocketError.TimedOut);
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // Somebody has answered, so there is a network.
        }
    }

    /// <summary>Gives another address to the first network card.</summary>
    private static void AddAddress(IPAddress address)
    {
        using RtNetlinkConnection connection = RtNetlinkConnection.Open().ThrowIfError("open netlink");
        int card = connection.GetLinks().ThrowIfError("list the cards").Where(static link => link.HardwareType == RtLink.Ethernet).Select(static link => link.Index).FirstOrDefault(1);
        connection.ReplaceAddress(new RtAddress(card, address, 24)).ThrowIfError("add an address");
    }

    /// <summary>Sends each connection of a port back what it sends, until the service ends.</summary>
    private static void Echo(ServiceContext context, int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        context.RunInBackground(async stopping =>
        {
            using (listener)
            {
                while (true)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync(stopping);
                    context.RunInBackground(stopping => EchoAsync(client, stopping));
                }
            }
        });
    }

    private static async Task EchoAsync(TcpClient client, CancellationToken stopping)
    {
        using (client)
        {
            try
            {
                await client.GetStream().CopyToAsync(client.GetStream(), stopping);
            }
            catch (IOException)
            {
                // The other side has gone.
            }
        }
    }

    /// <summary>Is a name server on this machine that knows one name, until the service ends.</summary>
    private static void AnswerNames(ServiceContext context, string name, IPAddress address)
    {
        var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 53));
        context.RunInBackground(async stopping =>
        {
            using (socket)
            {
                while (true)
                {
                    UdpReceiveResult question = await socket.ReceiveAsync(stopping);
                    if (CreateNameAnswer(question.Buffer, name, address) is { } answer) await socket.SendAsync(answer, question.RemoteEndPoint, stopping);
                }
            }
        });
    }

    /// <summary>Answers one question (RFC 1035): with the address, with nothing when it wants something else than an IPv4 address, or that the name does not exist.</summary>
    private static byte[]? CreateNameAnswer(ReadOnlySpan<byte> question, string name, IPAddress address)
    {
        const int HeaderLength = 12;
        const byte IsAnswer = 0x81, CanAskOthers = 0x80, UnknownName = 3;
        int end = HeaderLength;
        var labels = new List<string>();
        while (end < question.Length && question[end] is > 0 and < 64 && end + 1 + question[end] < question.Length)
        {
            labels.Add(Encoding.ASCII.GetString(question.Slice(end + 1, question[end])));
            end += 1 + question[end];
        }
        if (end + 5 > question.Length || question[end] != 0) return null;

        bool isKnown = string.Equals(string.Join('.', labels), name, StringComparison.OrdinalIgnoreCase);
        bool hasAddress = isKnown && BinaryPrimitives.ReadUInt16BigEndian(question[(end + 1)..]) == 1; // A
        byte[] header = [question[0], question[1], IsAnswer, isKnown ? CanAskOthers : (byte)(CanAskOthers | UnknownName), 0, 1, 0, (byte)(hasAddress ? 1 : 0), 0, 0, 0, 0];
        byte[] record = hasAddress ? [0xC0, HeaderLength, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, .. address.GetAddressBytes()] : []; // The name of the question, A, IN, 60 s
        return [.. header, .. question[HeaderLength..(end + 5)], .. record];
    }

    /// <param name="loop">The loop that reads.</param>
    /// <param name="name">The contract and its major version.</param>
    /// <param name="call">A call to make when it is open, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    private static async Task<string> OpenAsync(ServiceLoop loop, string name, Func<JsonRpcConnection, Task>? call, CancellationToken cancellationToken)
    {
        string[] parts = name.Split(' ');
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        await using var connection = new JsonRpcConnection(new PacketTransport(loop, own), new JsonRpcOptions { Context = loop });
        using (other) SendToSystem(CreateOpen(parts[0], int.Parse(parts[1])), other).ThrowIfError("sendmsg");
        connection.Start();
        try
        {
            if (call is not null)
            {
                await call(connection);
                return "allowed";
            }

            // System only speaks when it refuses.
            await connection.Completion.WaitAsync(s_timeout, cancellationToken);
            return "refused: The connection was closed without a reason.";
        }
        catch (TimeoutException)
        {
            return "allowed";
        }
        catch (JsonRpcException exception)
        {
            return $"refused: {exception.Code}: {exception.Permission ?? exception.Message}";
        }
    }

    /// <summary>
    /// Opens many connections to a contract, with the largest buffers that the kernel allows, and calls a method on each of them until no further call fits. It does not read the answers. The connections stay
    /// open until this is called again, or the other side ends them.
    /// </summary>
    /// <param name="arguments">The contract, its major version, the method, and how many connections.</param>
    /// <param name="cancellationToken">Stops to call.</param>
    private static async Task<string> CallAndNeverReadAsync(string[] arguments, CancellationToken cancellationToken)
    {
        foreach (OwnedFd socket in s_unread) socket.Dispose();
        s_unread.Clear();
        int count = int.Parse(arguments[3]);
        int sendBuffer = 0;
        var buffer = new byte[64 * 1024];
        for (int attempts = 0; s_unread.Count < count;)
        {
            (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            s_unread.Add(own);
            sendBuffer = MakeSendBufferLarge(other);
            using (other) SendToSystem(CreateOpen(arguments[0], int.Parse(arguments[1])), other).ThrowIfError("sendmsg");

            // System lets only a few connections of a client wait, so the next one is for after the first answer.
            LinuxResult<UnixRecvResult> answer = default;
            bool isOpen = TryCall(own, 0).IsSuccess;
            while (isOpen && (answer = Receive(own)).Error == LinuxError.TryAgain) await Task.Delay(1, cancellationToken);
            int length = isOpen && answer.IsSuccess ? answer.Value.BytesReceived : 0;
            if (length == 0 && ++attempts < 100)
            {
                // System closes one connection too many without a word, and counts those of the last time until it has seen their end.
                s_unread.Remove(own);
                own.Dispose();
                await Task.Delay(20, cancellationToken);
            }
            else if (!buffer.AsSpan(0, length).StartsWith("{\"jsonrpc\":\"2.0\",\"id\":0,\"result\":"u8))
            {
                return $"refused: connection {s_unread.Count}: {Encoding.UTF8.GetString(buffer, 0, length)}";
            }
        }

        // The other side reads some calls, then no more. It is so far when nothing fits for a while.
        int calls = 0;
        for (int pause = 0; pause < 10; pause++)
        {
            foreach (OwnedFd socket in s_unread)
            {
                LinuxResult<int> call;
                while ((call = TryCall(socket, calls + 1)).IsSuccess) (calls, pause) = (calls + 1, 0);
                if (call.Error != LinuxError.TryAgain) return $"refused: after {calls} calls: {call.Error}";
            }
            await Task.Delay(20, cancellationToken);
        }
        return $"allowed: {calls} calls, {sendBuffer} bytes in the socket of an answer";

        // The answers wait in the end that the other side gets. This side has created it, so it can ask for a larger buffer.
        static int MakeSendBufferLarge(OwnedFd socket)
        {
            const int Level = 1, SendBuffer = 7; // SOL_SOCKET, SO_SNDBUF
            using FdLease lease = socket.Borrow();
            using var view = new Socket(new SafeSocketHandle(lease.RawFd, ownsHandle: false));
            view.SetRawSocketOption(Level, SendBuffer, BitConverter.GetBytes(4 << 20));
            var size = new byte[sizeof(int)];
            view.GetRawSocketOption(Level, SendBuffer, size);
            return BitConverter.ToInt32(size);
        }

        LinuxResult<int> TryCall(OwnedFd socket, int id)
        {
            using FdLease lease = socket.Borrow();
            return UnixSocket.SendMsg(lease.Fd, Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{arguments[0]}}/{{arguments[2]}}"}"""), [], MsgFlags.DontWait | MsgFlags.NoSignal);
        }

        LinuxResult<UnixRecvResult> Receive(OwnedFd socket)
        {
            using FdLease lease = socket.Borrow();
            return UnixSocket.ReceivePacket(lease.Fd, buffer);
        }
    }

    /// <summary>Sets the time to what it is.</summary>
    private static unsafe void SetClock()
    {
        const int clockRealtime = 0;
        long* time = stackalloc long[2];
        if (GetTime(clockRealtime, time) != 0 || SetTime(clockRealtime, time) != 0) throw new LinuxException(new LinuxError(Marshal.GetLastPInvokeError()), "clock_settime");
    }

    [LibraryImport("libc", EntryPoint = "clock_gettime", SetLastError = true)]
    private static unsafe partial int GetTime(int clock, long* time);

    [LibraryImport("libc", EntryPoint = "clock_settime", SetLastError = true)]
    private static unsafe partial int SetTime(int clock, long* time);

    private static string ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget ?? "?";
        }
        catch (IOException)
        {
            return "closed meanwhile";
        }
    }
}
