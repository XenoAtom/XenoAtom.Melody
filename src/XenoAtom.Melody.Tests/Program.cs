// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Tests;

// ServiceSandboxTests starts this assembly as a service. The test runner does not use this method.
return OperatingSystem.IsLinux() ? SandboxProbe.Run() : 1;

/// <summary>What .NET runs before the program when a variable names this assembly, as it does with the agent of Hot Reload.</summary>
internal static class StartupHook
{
    internal static bool HasRun { get; private set; }

    public static void Initialize() => HasRun = true;
}

namespace XenoAtom.Melody.Tests
{
    /// <summary>
    /// A program in the sandbox of a service. It does what a request on its control connection says, and answers with the error number of
    /// the kernel: 0 if the sandbox allows it.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    internal static unsafe class SandboxProbe
    {
        private static OwnedFd? s_received;

        internal static int Run()
        {
            var control = new BorrowedFd(ComponentSupervisor.ServiceControlFd);
            byte[] buffer = new byte[4096];
            while (true)
            {
                using UnixRecvResult request = UnixSocket.RecvMsg(control, buffer, maxFds: 1, MsgFlags.None).ThrowIfError("receive a request");
                if (request.BytesReceived == 0) return 0;
                if (request.ReceivedFds.Count > 0) s_received = new OwnedFd(request.ReceivedFds[0].Detach());

                string[] words = Encoding.UTF8.GetString(buffer, 0, request.BytesReceived).Split(' ');
                string answer;
                try
                {
                    answer = Do(words[0], words[1..]);
                }
                catch (Exception ex)
                {
                    answer = $"{ex.GetType().Name}: {ex.Message}";
                }

                UnixSocket.SendMsg(control, Encoding.UTF8.GetBytes(answer)).ThrowIfError("answer");
                if (words[0] == "throw") throw new InvalidOperationException(string.Join(' ', words[1..]));
                if (words[0] == "hang")
                {
                    while (true)
                    {
                    }
                }
            }
        }

        // The code of Melody never calls it, so LinuxSyscallId does not have it.
        private static int MknodAt => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 33 : 259;

        private static string Print(string text)
        {
            Console.Error.WriteLine(text);
            return "0";
        }

        private static string Do(string command, string[] args) => command switch
        {
            "hang" or "throw" => "0",
            "print" => Print(string.Join(' ', args)),
            "read" => File.ReadAllText(args[0]),
            "list" => string.Join(' ', Directory.GetFileSystemEntries(args[0]).Select(Path.GetFileName).Order(StringComparer.Ordinal)),
            "links" => string.Join('\n', Directory.GetFileSystemEntries(args[0]).Select(static path => $"{Path.GetFileName(path)} {new FileInfo(path).LinkTarget}")),
            "has-run-hook" => StartupHook.HasRun.ToString(),
            "environment" => string.Join('\n', Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.Ordinal).Select(static key => $"{key}={Environment.GetEnvironmentVariable(key)}")),
            "open" => Open(args[0], int.Parse(args[1])),
            "ioctl" => Ioctl(args[0], args.Length > 1 ? nint.Parse(args[1]) : 0x5401), // TCGETS: a file that is no terminal answers ENOTTY, unless Landlock refuses the call before.
            "fill" => Fill(int.Parse(args[0])),
            "mkdir" => WithPath(args[0], static path => LinuxSyscall.Syscall3(LinuxSyscallId.MkdirAt, -100, path, 0x1C0)),
            "execute" => Execute(args[0]),
            "call" => Call(Enum.Parse<LinuxSyscallId>(args[0]), [.. args[1..].Select(nint.Parse)]),
            "bind" => Listen(int.Parse(args[0]), int.Parse(args[1]), int.Parse(args[2]), listen: false),
            "listen" => Listen(int.Parse(args[0]), int.Parse(args[1]), int.Parse(args[2]), listen: true),
            "connect" => Connect(2, int.Parse(args[0]), Address(2, int.Parse(args[1]))),
            "connect-loopback" => Connect(2, 1, [.. Address(2, int.Parse(args[0]))[..4], 127, 0, 0, 1, .. new byte[8]]),
            "keep-connection" => KeepConnection(args[0], int.Parse(args[1])),
            "make-socket" => MakeSocket(args[0]),
            "make-pipe" => WithPath(args[0], static path => LinuxSyscall.RawSyscall4(MknodAt, -100, path, 0x11B0 /* a named pipe, 0660 */, 0)),
            "connect-unix" => Connect(1, int.Parse(args[0]), UnixAddress(args[1])),
            "send-unix" => SendTo(UnixAddress(args[0])),
            "send-buffer" => MakeSendBufferLarge(int.Parse(args[0])),
            "set-time" => SetTime(),
            "abort-connections" => AbortConnections(int.Parse(args[0])),
            "received-read" => WithReceived(static fd => { byte* buffer = stackalloc byte[8192]; return LinuxSyscall.Syscall3(LinuxSyscallId.Read, fd, (nint)buffer, 8192); }),
            "received-write" => WithReceived(static fd => { byte text = (byte)'x'; return LinuxSyscall.Syscall3(LinuxSyscallId.Write, fd, (nint)(&text), 1); }),
            "received-fill" => FillReceived(int.Parse(args[0])),
            "received-reopen" => Open($"/proc/self/fd/{s_received!.DangerousGetRawFd()}", int.Parse(args[0])),
            "received-accept" => WithReceived(static fd => LinuxSyscall.Syscall4(LinuxSyscallId.Accept4, fd, 0, 0, 0)),
            "received-events" => ReadEvents(args[0]),
            "inode" => Inode(args[0]),
            "available-memory" => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes.ToString(),
            "chown" => WithPath(args[0], path => LinuxSyscall.Syscall5(LinuxSyscallId.FchownAt, -100, path, 0, int.Parse(args[1]), 0x100 /* AT_SYMLINK_NOFOLLOW */)),
            "chmod" => WithPath(args[0], path => LinuxSyscall.Syscall3(LinuxSyscallId.FchmodAt, -100, path, Convert.ToInt32(args[1], 8))),
            "make-device" => WithPath(args[0], static path => LinuxSyscall.RawSyscall4(MknodAt, -100, path, 0x21B0 /* a character device, 0660 */, 0x103 /* null */)),
            "link" => WithPath(args[0], target => WithPathRaw(args[1], path => LinuxSyscall.Syscall3(LinuxSyscallId.SymlinkAt, target, -100, path))),
            "delete" => WithPath(args[0], static path => LinuxSyscall.Syscall3(LinuxSyscallId.UnlinkAt, -100, path, 0)),
            "delete-directory" => WithPath(args[0], static path => LinuxSyscall.Syscall3(LinuxSyscallId.UnlinkAt, -100, path, 0x200 /* AT_REMOVEDIR */)),
            "load-module" => LoadModule(args[0]),
            "load-file" => LoadModuleFile(args[0]),
            "run" => RunProgram(args[0], args[1..]),
            _ => throw new ArgumentException(command),
        };

        private static string Inode(string path)
        {
            LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.None, StatxMask.Ino, out StatxBuffer stat).ThrowIfError(path);
            return stat.Inode.ToString();
        }

        // As the service for devices does it, with the modules that the module needs.
        private static string LoadModule(string name)
        {
            string directory = Directory.GetDirectories("/lib/modules").Single();
            var loader = new ModuleLoader();
            loader.AttachDatabase(KernelModuleDatabase.TryLoadFromDirectory(directory)!);
            ModuleLoadReport report = loader.LoadByNameOrAlias(name);
            return string.Join('\n', report.Items.Select(static item => $"{Path.GetFileName(item.ModulePath)} {item.Loaded} {item.Error}"));
        }

        private static string LoadModuleFile(string path)
        {
            nint fd = OpenRaw(path, 0);
            if (fd < 0) return $"open {Error(fd)}";
            nint result = WithPathRaw("", options => LinuxSyscall.Syscall3(LinuxSyscallId.FinitModule, fd, options, 0));
            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        // Waits for the event of a device whose path contains the text. The monitor closes the socket.
        private static string ReadEvents(string text)
        {
            using var monitor = new UeventMonitor();
            monitor.Subscribe(s_received!);
            string? found = null;
            monitor.UeventReceived += message => found ??= message.DevPath?.Contains(text, StringComparison.Ordinal) == true ? $"{message.Action} {message.Subsystem}" : null;
            for (int i = 0; i < 100 && found is null; i++)
            {
                monitor.PollPendingEvents();
                if (found is null) Thread.Sleep(50);
            }

            return found ?? "nothing";
        }

        // The exit code of a program, and what it says.
        private static string RunProgram(string path, string[] args)
        {
            try
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
                Task<string> errors = process.StandardError.ReadToEndAsync();
                string output = process.StandardOutput.ReadToEnd() + errors.Result;
                process.WaitForExit();
                return $"{process.ExitCode} {output.Trim()}";
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return $"not started: {ex.NativeErrorCode}";
            }
        }

        private static string Error(nint result) => (result < 0 ? -result : 0).ToString();

        private static string Call(LinuxSyscallId id, nint[] args)
        {
            Array.Resize(ref args, 6);
            return Error(LinuxSyscall.Syscall6(id, args[0], args[1], args[2], args[3], args[4], args[5]));
        }

        private static string WithReceived(Func<int, nint> use)
        {
            using FdLease lease = s_received!.Borrow();
            return Error(use(lease.RawFd));
        }

        private static nint OpenRaw(string path, int flags)
        {
            fixed (byte* name = Encoding.UTF8.GetBytes(path + '\0')) return LinuxSyscall.Syscall4(LinuxSyscallId.OpenAt, -100, (nint)name, flags, 0x180);
        }

        private static string Open(string path, int flags)
        {
            nint fd = OpenRaw(path, flags);
            if (fd >= 0) LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(fd);
        }

        // Uses so many MiB of memory.
        private static string Fill(int size)
        {
            new Span<byte>(System.Runtime.InteropServices.NativeMemory.Alloc((nuint)size << 20), size << 20).Fill(1);
            return "0";
        }

        private static string FillReceived(int size)
        {
            byte[] data = new byte[1 << 20];
            string answer = "0";
            for (int i = 0; i < size && answer == "0"; i++)
            {
                answer = WithReceived(fd =>
                {
                    fixed (byte* start = data) return LinuxSyscall.Syscall3(LinuxSyscallId.Write, fd, (nint)start, data.Length);
                });
            }
            return answer;
        }

        private static string Ioctl(string path, nint command)
        {
            nint fd = OpenRaw(path, 0);
            if (fd < 0) return $"open {Error(fd)}";
            byte* buffer = stackalloc byte[256];
            nint result = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, fd, command, (nint)buffer);
            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        private static string Execute(string path)
        {
            File.WriteAllText(path, "no program");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = false })!;
                return "0";
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return ex.NativeErrorCode.ToString();
            }
        }

        private static string WithPath(string path, Func<nint, nint> use) => Error(WithPathRaw(path, use));

        private static nint WithPathRaw(string path, Func<nint, nint> use)
        {
            fixed (byte* name = Encoding.UTF8.GetBytes(path + '\0')) return use((nint)name);
        }

        private static byte[] Address(int family, int port)
        {
            byte[] address = new byte[family == 2 ? 16 : 28]; // struct sockaddr_in and sockaddr_in6, with the address that means any
            BinaryPrimitives.WriteUInt16LittleEndian(address, (ushort)family);
            BinaryPrimitives.WriteUInt16BigEndian(address.AsSpan(2), (ushort)port);
            return address;
        }

        /// <summary>Asks for a send buffer of 4 MiB with an option, and answers with the size that the socket has then, or with the error number. The option 0 asks for nothing.</summary>
        private static string MakeSendBufferLarge(int option)
        {
            const int Level = 1, SendBuffer = 7; // SOL_SOCKET, SO_SNDBUF
            (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            using (own)
            using (other)
            using (FdLease lease = own.Borrow())
            {
                int bytes = 4 << 20, length = sizeof(int);
                nint result = option == 0 ? 0 : LinuxSyscall.Syscall5(LinuxSyscallId.SetSockOpt, lease.RawFd, Level, option, (nint)(&bytes), sizeof(int));
                if (result < 0) return $"error {Error(result)}";
                LinuxSyscall.Syscall5(LinuxSyscallId.GetSockOpt, lease.RawFd, Level, SendBuffer, (nint)(&bytes), (nint)(&length));
                return bytes.ToString();
            }
        }

        // A name that starts with '@' is an abstract one.
        private static byte[] UnixAddress(string name) => [1, 0, .. Encoding.UTF8.GetBytes(name.Replace('@', '\0'))];

        // Port -1 is a listen without bind.
        private static string Listen(int family, int type, int port, bool listen)
        {
            nint fd = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, family, type, 0);
            if (fd < 0) return $"socket {Error(fd)}";
            nint result = 0;
            if (port >= 0)
            {
                byte[] address = Address(family, port);
                fixed (byte* data = address) result = LinuxSyscall.Syscall3(LinuxSyscallId.Bind, fd, (nint)data, address.Length);
            }

            if (listen && result >= 0)
            {
                result = LinuxSyscall.Syscall2(LinuxSyscallId.Listen, fd, 1);
                if (result < 0) result = -1000 + result; // Tells which call was refused.
            }

            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        private static string Connect(int family, int type, byte[] address)
        {
            nint fd = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, family, type, 0);
            if (fd < 0) return $"socket {Error(fd)}";
            nint result;
            fixed (byte* data = address) result = LinuxSyscall.Syscall3(LinuxSyscallId.Connect, fd, (nint)data, address.Length);
            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        private static System.Net.Sockets.Socket? s_connection;

        // As the HTTP client of .NET does it, which uses an IPv6 socket for every address. The connection stays open until the next one.
        private static string KeepConnection(string text, int port)
        {
            s_connection?.Dispose();
            s_connection = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                s_connection.Connect(new System.Net.DnsEndPoint("127.0.0.1", port));
                s_connection.Send(Encoding.UTF8.GetBytes(text));
                return "0";
            }
            catch (System.Net.Sockets.SocketException ex)
            {
                return ex.SocketErrorCode.ToString();
            }
        }

        private static string MakeSocket(string path)
        {
            nint fd = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, 1, 1, 0);
            if (fd < 0) return $"socket {Error(fd)}";
            byte[] address = UnixAddress(path);
            nint result;
            fixed (byte* data = address) result = LinuxSyscall.Syscall3(LinuxSyscallId.Bind, fd, (nint)data, address.Length);
            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        private static string SendTo(byte[] address)
        {
            nint fd = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, 1, 2 /* SOCK_DGRAM */, 0);
            if (fd < 0) return $"socket {Error(fd)}";
            byte text = 1;
            nint result;
            fixed (byte* data = address) result = LinuxSyscall.Syscall6(LinuxSyscallId.SendTo, fd, (nint)(&text), 1, 0, (nint)data, address.Length);
            LinuxSyscall.Syscall1(LinuxSyscallId.Close, fd);
            return Error(result);
        }

        // How many descriptors are left after connections that the program ended with a reset, as a server does.
        private static string AbortConnections(int port)
        {
            int before = CountSockets();
            for (int i = 0; i < 5; i++)
            {
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                socket.Connect(System.Net.IPAddress.Loopback, port);
                socket.Close(0);
            }

            return (CountSockets() - before).ToString();

            static int CountSockets() => Directory.GetFileSystemEntries("/proc/self/fd").Count(static path => new FileInfo(path).LinkTarget?.StartsWith("socket:", StringComparison.Ordinal) == true);
        }

        // Sets the time to what it is.
        private static string SetTime()
        {
            long* time = stackalloc long[2];
            TimeSpan now = DateTime.UtcNow - DateTime.UnixEpoch;
            (time[0], time[1]) = ((long)now.TotalSeconds, now.Ticks % TimeSpan.TicksPerSecond * 100);
            string first = Error(LinuxSyscall.Syscall2(LinuxSyscallId.ClockSetTime, 0, (nint)time));
            time[1] /= 1000; // struct timeval
            return $"{first} {Error(LinuxSyscall.Syscall2(LinuxSyscallId.SetTimeOfDay, (nint)time, 0))}";
        }
    }
}
