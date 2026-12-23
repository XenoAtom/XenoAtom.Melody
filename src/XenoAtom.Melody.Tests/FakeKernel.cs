// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Tests;

/// <summary>Builds core dumps like those of the kernel.</summary>
internal static class CoreDumpBuilder
{
    internal const int SigSegv = 11;

    /// <summary>The place of the first note.</summary>
    internal const int NotesOffset = 64 + 2 * 56;

    /// <summary>Finds the content of <c>NT_FILE</c>: the little-endian type is followed by the padded name of the note.</summary>
    internal static int FileNoteOffset(byte[] core) => core.AsSpan().IndexOf("ELIFCORE\0"u8) + 12;

    /// <summary>Builds a core dump as <c>elf_core_dump</c> of fs/binfmt_elf.c writes it: the notes of the process come after the first thread.</summary>
    internal static byte[] BuildCore(bool x64, int memoryBytes = 4096, string path = "/usr/lib/libtest.so", int files = 1, ulong? fileCount = null, int threads = 2)
    {
        var notes = new MemoryStream();
        WriteNote(1, ThreadStatus(130, 0x7000_0000_1234));
        byte[] process = new byte[136];
        BinaryPrimitives.WriteInt32LittleEndian(process.AsSpan(16), 910);
        "dotnet"u8.CopyTo(process.AsSpan(40));
        "/usr/dotnet/dotnet /demo/Demo.dll "u8.CopyTo(process.AsSpan(56));
        WriteNote(3, process);
        byte[] signal = new byte[128];
        BinaryPrimitives.WriteInt32LittleEndian(signal, SigSegv);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(16), 16);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(20), 1);
        BinaryPrimitives.WriteInt32LittleEndian(signal.AsSpan(24), 77);
        WriteNote(0x53494749, signal);
        WriteNote(6, new byte[320]);

        var list = new MemoryStream();
        WriteWords(list, fileCount ?? (ulong)files, 4096);
        for (int i = 0; i < files; i++) WriteWords(list, 0x7000_0000_1000 + (ulong)i * 0x1000, 0x7000_0000_2000 + (ulong)i * 0x1000, 3);
        for (int i = 0; i < files; i++) list.Write(Encoding.UTF8.GetBytes((i == 0 ? path : path + i) + "\0"));
        WriteNote(0x46494C45, list.ToArray());
        WriteNote(2, new byte[512]);
        for (int i = 1; i < threads; i++)
        {
            WriteNote(1, ThreadStatus(122 + i, 0x1111));
            WriteNote(2, new byte[512]);
        }

        byte[] core = new byte[NotesOffset + (int)notes.Length + memoryBytes];
        new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1 }.CopyTo(core, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(16), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(18), (ushort)(x64 ? 62 : 183));
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(32), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(52), 64);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(54), 56);
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(56), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(64), 4);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 8), NotesOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 32), (ulong)notes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(64 + 56), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 56 + 8), (ulong)(NotesOffset + notes.Length));
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(64 + 56 + 32), (ulong)memoryBytes);
        notes.ToArray().CopyTo(core, NotesOffset);
        new Random(1).NextBytes(core.AsSpan(NotesOffset + (int)notes.Length));
        return core;

        byte[] ThreadStatus(int threadId, ulong programCounter)
        {
            byte[] status = new byte[x64 ? 336 : 392];
            BinaryPrimitives.WriteInt32LittleEndian(status.AsSpan(32), threadId);
            BinaryPrimitives.WriteUInt64LittleEndian(status.AsSpan(112 + (x64 ? 16 : 32) * 8), programCounter);
            return status;
        }

        void WriteNote(uint type, byte[] data)
        {
            Span<byte> header = stackalloc byte[20];
            header.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(header, 5);
            BinaryPrimitives.WriteUInt32LittleEndian(header[4..], (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header[8..], type);
            "CORE"u8.CopyTo(header[12..]);
            notes.Write(header);
            notes.Write(data);
            notes.Write(new byte[(4 - data.Length % 4) % 4]);
        }

        static void WriteWords(Stream stream, params ReadOnlySpan<ulong> words) => stream.Write(MemoryMarshal.AsBytes(words));
    }
}

/// <summary>
/// The side of the kernel in the protocol of <c>coredump_sock_request</c>, fs/coredump.c. A test process cannot name its own
/// socket to the kernel: <c>kernel.core_pattern</c> is global, and only the first mount namespace can set a socket.
/// </summary>
internal sealed class FakeKernel : IDisposable
{
    private readonly OwnedFd _socket;
    private readonly OwnedFd? _server;
    private readonly Task<CoreDumpMode> _run;
    private volatile bool _isClosed;

    /// <param name="core">What the kernel sends, or <see langword="null"/> when the process is killed before.</param>
    /// <param name="requestBytes">The size of the request.</param>
    /// <param name="mark">What the kernel says about the answer.</param>
    /// <param name="keepOpen">Whether the kernel stops to send without an end.</param>
    /// <param name="listener">The path of the socket that the server listens on, or <see langword="null"/> to connect with <see cref="Server"/>.</param>
    internal FakeKernel(byte[]? core, int requestBytes = 16, CoreDumpMark mark = CoreDumpMark.Accepted, bool keepOpen = false, string? listener = null)
    {
        if (listener is null)
        {
            (_socket, _server) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec).ThrowIfError();
            using FdLease server = _server.Borrow();
            LinuxIO.Fcntl(server.Fd, FcntlCommand.SetFl, (int)SocketType.NonBlocking).ThrowIfError();
        }
        else
        {
            _socket = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec).ThrowIfError();
            using FdLease socket = _socket.Borrow();
            UnixSocket.Connect(socket.Fd, Encoding.UTF8.GetBytes(listener)).ThrowIfError();
        }

        _run = Task.Run(() => Run(core, requestBytes, mark, keepOpen));
    }

    internal OwnedFd Server => _server ?? throw new InvalidOperationException("The server accepts the connection itself.");

    internal int Sent { get; private set; }

    /// <summary>Gets whether the server has closed the connection for which it asked the process to wait.</summary>
    internal bool IsReleased => _isClosed;

    /// <summary>Waits until the kernel side is done, and returns the mode the server asked for.</summary>
    internal CoreDumpMode WaitForEnd()
    {
        Assert.IsTrue(_run.Wait(TimeSpan.FromSeconds(10)));
        return _run.Result;
    }

    private CoreDumpMode Run(byte[]? core, int requestBytes, CoreDumpMark mark, bool keepOpen)
    {
        using FdLease lease = _socket.Borrow();
        if (core is null)
        {
            UnixSocket.Shutdown(lease.Fd, ShutdownHow.ReadWrite).ThrowIfError();
            return CoreDumpMode.None;
        }

        byte[] request = new byte[requestBytes];
        BinaryPrimitives.WriteInt32LittleEndian(request, requestBytes);
        BinaryPrimitives.WriteInt32LittleEndian(request.AsSpan(4), 16);
        request[8] = 0xF;
        UnixSocket.SendMsg(lease.Fd, request).ThrowIfError();

        byte[] ack = new byte[16];
        LinuxResult<int> answer = LinuxIO.Read(lease.Fd, ack);
        if (answer.IsError) return CoreDumpMode.None; // The server closed the connection without an answer.
        Assert.AreEqual(16, answer.Value);
        Assert.AreEqual(16, BinaryPrimitives.ReadInt32LittleEndian(ack));
        Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(ack.AsSpan(4)));
        var mode = (CoreDumpMode)BinaryPrimitives.ReadUInt64LittleEndian(ack.AsSpan(8));
        UnixSocket.SendMsg(lease.Fd, BitConverter.GetBytes((uint)mark)).ThrowIfError();
        if ((mode & CoreDumpMode.Kernel) != 0 && mark == CoreDumpMark.Accepted)
        {
            while (Sent < core.Length)
            {
                var sent = UnixSocket.SendMsg(lease.Fd, core.AsSpan(Sent, Math.Min(4096, core.Length - Sent)));
                if (sent.IsError) break; // The server closed the connection.
                Sent += sent.Value;
            }
        }

        if (!keepOpen) _ = UnixSocket.Shutdown(lease.Fd, ShutdownHow.Write);
        if ((mode & CoreDumpMode.Wait) != 0)
        {
            // coredump_sock_wait: the process ends when the server has closed the connection.
            while (LinuxIO.Read(lease.Fd, ack) is { IsSuccess: true, Value: > 0 })
            {
            }

            _isClosed = true;
        }

        return mode;
    }

    public void Dispose()
    {
        _ = _run.Wait(TimeSpan.FromSeconds(10));
        _socket.Dispose();
        _server?.Dispose();
    }
}
