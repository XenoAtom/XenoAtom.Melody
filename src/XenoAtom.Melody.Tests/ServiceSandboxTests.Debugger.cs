// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Stopwatch = System.Diagnostics.Stopwatch;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

// The place of a debugger beside a service. The debugger of these tests is a shell, which tells what it can do.
public sealed partial class ServiceSandboxTests
{
    private const string ShellProgram = "busybox", DotnetDebugger = "XenoAtom.Melody.TestDebugger";

    [TestMethod]
    public void Debugger_SeesOnlyTheService()
    {
        using var files = new DebuggerFolder();
        using Service service = Start(new(), development: new()), other = Start(new(), userId: 901, group: Group + "-other", development: new());
        string[] mounts = service.Mounts("/");
        int pid = service.Process.Pid;
        using DebuggerProcess debugger = _supervisor.StartDebugger(service.Process.SandboxAccess!, new DebuggerLaunch(files.Path, ShellProgram, ["sh"]));
        using var shell = new DebuggerShell(debugger);

        // The user of the service, without any right that a program could use.
        string status = shell.Run("b cat /proc/self/status");
        StringAssert.Matches(status, new(@"^Uid:\t900\t900\t900\t900$[\s\S]*^Gid:\t900\t900\t900\t900$[\s\S]*^Groups:\t *$", global::System.Text.RegularExpressions.RegexOptions.Multiline));
        foreach (string line in new[] { "CapInh", "CapPrm", "CapEff", "CapBnd", "CapAmb" }) Assert.Contains($"{line}:\t0000000000000000", status);
        Assert.Contains("NoNewPrivs:\t1", status);

        // The files of the service, with the pipes of its runtime, and two folders of its own.
        string[] own = [.. shell.Run("b cat /proc/self/mountinfo").Split('\n').Select(static line => line.Split(' ')[4]).Order(StringComparer.Ordinal)];
        CollectionAssert.AreEqual((string[])[.. mounts.Append(ComponentSupervisor.DebuggerDirectory).Append(ComponentSupervisor.DebuggerHome).Order(StringComparer.Ordinal)], own);
        StringAssert.Matches(shell.Run("b ls $TMPDIR"), new($@"^clr-debug-pipe-{pid}-\d+-in\nclr-debug-pipe-{pid}-\d+-out\ndotnet-diagnostic-{pid}-\d+-socket$"));
        Assert.AreEqual($"DOTNET_EnableDiagnostics=0\nDOTNET_ROOT=/usr/dotnet\nHOME={ComponentSupervisor.DebuggerHome}\nTMPDIR={Diagnostics}",
            string.Join('\n', shell.Run("b env").Split('\n').Where(static line => !line.StartsWith("PWD=", StringComparison.Ordinal) && !line.StartsWith("SHLVL=", StringComparison.Ordinal)).Order(StringComparer.Ordinal)));
        Assert.AreEqual(ComponentSupervisor.DebuggerDirectory, shell.Run("pwd"));
        Assert.Contains("Read-only file system", shell.Run("echo x > new"));
        Assert.AreEqual("", shell.Run("b ls -A $HOME"));
        Assert.AreEqual("x", shell.Run("echo x > $HOME/file; b cat $HOME/file"));
        Assert.Contains("Read-only file system", shell.Run("b mkdir /melody/other"));

        // It can look into the service, and into nobody else.
        CollectionAssert.AreEqual(new[] { pid, debugger.Process.Pid }.Order().ToArray(), shell.Run("for f in /proc/[0-9]*; do echo ${f#/proc/}; done").Split('\n').Select(int.Parse).Order().ToArray());
        Assert.Contains("libcoreclr.so", shell.Run($"b cat /proc/{pid}/maps"));
        Assert.Contains("No such file or directory", shell.Run($"b cat /proc/{other.Process.Pid}/maps"));
        Assert.Contains("ermitted", shell.Run($"kill -9 {other.Process.Pid}"));
        Assert.IsFalse(other.Process.TryPollExit(out _));

        // A network without anything, which is neither the one of the machine nor that of the service.
        string network = shell.Run("b readlink /proc/self/ns/net");
        Assert.AreNotEqual(new FileInfo("/proc/self/ns/net").LinkTarget, network);
        Assert.AreNotEqual(GetNetwork(service), network);
        StringAssert.Matches(shell.Run("b tail -n +3 /proc/self/net/dev"), new(@"^\s*lo:[^\n]*$"));

        // Limits of its own.
        string group = $"{_cgroups}/debugger/{Id}";
        Assert.AreEqual($"{ComponentSupervisor.DebuggerQuota.MemoryBytes}", File.ReadAllText($"{group}/memory.max").Trim());
        Assert.AreEqual($"{debugger.Process.Pid}", File.ReadAllText($"{group}/cgroup.procs").Trim());
        Assert.AreEqual($"{pid}", File.ReadAllText($"{_cgroups}/{Group}/cgroup.procs").Trim());

        // The service sees nothing of it, and cannot reach it.
        CollectionAssert.AreEqual(mounts, service.Mounts("/"));
        Assert.AreEqual(NotFound, service.Ask($"open {ComponentSupervisor.DebuggerDirectory}/{ShellProgram} 0"));
        Assert.AreEqual(NotFound, service.Ask($"open {ComponentSupervisor.DebuggerHome}/file 0"));
        Assert.AreEqual(Denied, service.Ask($"open {ComponentSupervisor.DebuggerDirectory} 0"));
        Assert.AreEqual(ReadOnlyFiles, service.Ask($"open {ComponentSupervisor.DebuggerDirectory}/new {CreateFile}"));
        Assert.Contains(service.Ask($"open /proc/{debugger.Process.Pid}/status 0"), (string[])[NotFound, NotPermitted], "The two share one /proc: a process that one of them has looked up is known there.");
        Assert.AreEqual(NotPermitted, service.Ask($"call {LinuxSyscallId.Kill} {debugger.Process.Pid} 9"));
        AssertRefusedForAll(service, listens: true);
    }

    [TestMethod]
    public void Debugger_LeavesNothing()
    {
        using var files = new DebuggerFolder();
        using Service service = Start(new(), development: new());
        SandboxAccess access = service.Process.SandboxAccess!;
        using (Launch(access, "exit")) { }
        int descriptors = CountDescriptors(), networks = Count(CloneFlags.NewNet), views = Count(CloneFlags.NewMount);
        for (int i = 0; i < 4; i++)
        {
            using DebuggerProcess debugger = Launch(access, "read line; echo $line; echo an error >&2; b sleep 1000 & read line");
            using (OwnedFd connection = debugger.TakeConnection())
            {
                Write(connection, "hello\n"u8.ToArray());
                Assert.AreEqual("hello\n", Encoding.UTF8.GetString(Read(connection, 6)));
                using FdLease input = debugger.Input.Borrow();
                var hangUp = new PollFd(input.Fd, PollEvents.ReadHangUp);
                Assert.AreEqual(0, Poll.Wait([hangUp], TimeSpan.Zero).ThrowIfError());
                Assert.IsFalse(debugger.Process.TryPollExit(out _));
                Assert.ThrowsExactly<InvalidOperationException>(() => debugger.TakeConnection());
            }

            // The end of the editor is seen, and the shell ends with its input. What it has started ends with its group.
            using (FdLease input = debugger.Input.Borrow()) Assert.AreEqual(1, Poll.Wait([new PollFd(input.Fd, PollEvents.ReadHangUp)], s_timeout).ThrowIfError());
            if (i < 2) Assert.IsTrue(debugger.Process.WaitForExit(s_timeout));
            debugger.KillAndRemoveGroup(s_timeout);
            Assert.IsTrue(debugger.Process.WaitForExit(s_timeout));
            Assert.IsFalse(Directory.Exists($"{_cgroups}/debugger/{Id}"));
            Assert.Contains("an error", debugger.ReadErrors());
        }

        // Without a word, as after the end of System.
        Launch(access, "read line").Dispose();
        Assert.IsTrue(SpinWait.SpinUntil(() => File.ReadAllText($"{_cgroups}/debugger/{Id}/cgroup.procs").Length == 0, s_timeout));
        Assert.AreEqual(descriptors, CountDescriptors());
        Assert.IsTrue(SpinWait.SpinUntil(() => Count(CloneFlags.NewNet) == networks && Count(CloneFlags.NewMount) == views, s_timeout), $"{Count(CloneFlags.NewNet)} networks and {Count(CloneFlags.NewMount)} views, before {networks} and {views}");
        Assert.IsFalse(service.Process.TryPollExit(out _));

        DebuggerProcess Launch(SandboxAccess access, string script) => _supervisor.StartDebugger(access, new DebuggerLaunch(files.Path, ShellProgram, ["sh", "-c", DebuggerShell.Prepare + script]));
        static int Count(CloneFlags type) => ComponentFileViewTests.ListNamespaces(type).Length;
        static int CountDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd").Length;
    }

    [TestMethod]
    [DataRow("nothing")]
    [DataRow("attach")]
    [DataRow("attach stop continue")]
    [DataRow("attach stop")]
    public void DebuggerOfDotnet_DoesNoHarmWhenItEnds(string commands)
    {
        string folder = Directory.CreateTempSubdirectory("melody-debugger-").FullName;
        try
        {
            MakeProgram(folder);
            foreach (string file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "debugger"))) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
            MakeProgram($"{folder}/{DotnetDebugger}");
            using Service service = Start(new(), development: new());
            for (int i = 0; i < 2; i++)
            {
                using DebuggerProcess debugger = _supervisor.StartDebugger(service.Process.SandboxAccess!, new DebuggerLaunch(folder, DotnetDebugger, ["one", "two words"]));
                using OwnedFd connection = debugger.TakeConnection();
                foreach (string command in commands.Split(' '))
                {
                    Write(connection, Encoding.UTF8.GetBytes($"{command}\n"));
                    var answer = new List<byte>();
                    while (answer.Count == 0 || answer[^1] != '\n') answer.AddRange(Read(connection, 1));
                    Console.WriteLine($"{command}: {Encoding.UTF8.GetString([.. answer])}");
                }
                debugger.KillAndRemoveGroup(s_timeout);
                Console.WriteLine($"errors: {debugger.ReadErrors()}");
                long start = Stopwatch.GetTimestamp();
                service.Send("available-memory");
                using FdLease lease = service.ControlLease();
                Console.WriteLine($"answers: {Poll.Wait([new PollFd(lease.Fd, PollEvents.In)], TimeSpan.FromSeconds(10)).ThrowIfError()} after {Stopwatch.GetElapsedTime(start).TotalMilliseconds} ms, ended: {service.Process.TryPollExit(out ProcessExitStatus status)} {status.ExitCode} {status.Signal}");
                Console.WriteLine(File.ReadAllText($"/proc/{service.Process.Pid}/status"));
                service.Ask("available-memory");
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public void WrongDebugger_StartsNoProcess()
    {
        using var files = new DebuggerFolder();
        File.WriteAllText($"{files.Path}/text", "no program");
        MakeProgram($"{files.Path}/text");
        using Service service = Start(new(), development: new());
        SandboxAccess access = service.Process.SandboxAccess!;
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, Assert.ThrowsExactly<LinuxException>(() => _supervisor.StartDebugger(access, new(files.Path, "other", []))).Error);
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, Assert.ThrowsExactly<LinuxException>(() => _supervisor.StartDebugger(access, new($"{files.Path}/none", ShellProgram, []))).Error);
        Assert.AreEqual("ENOEXEC", Assert.ThrowsExactly<LinuxException>(() => _supervisor.StartDebugger(access, new(files.Path, "text", []))).Error.ToString().Split(' ')[0]);
        Assert.IsFalse(Directory.Exists($"{_cgroups}/debugger/{Id}"));

        // Its process has gone, and System has let go of it.
        service.Process.KillGroup();
        Assert.IsTrue(service.Process.WaitForExit(s_timeout));
        service.Process.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => _supervisor.StartDebugger(access, new(files.Path, ShellProgram, [])));
    }

    private static void MakeProgram(string path)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        File.SetUnixFileMode(path, (UnixFileMode)0x1ED /* 0755 */);
    }

    /// <summary>The folder of a debugger, with a shell and its tools in one program.</summary>
    private sealed class DebuggerFolder : IDisposable
    {
        internal DebuggerFolder()
        {
            MakeProgram(Path);
            File.Copy("/bin/busybox", $"{Path}/{ShellProgram}");
        }

        internal string Path { get; } = Directory.CreateTempSubdirectory("melody-debugger-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>Gives commands to a shell over its standard input.</summary>
    private sealed class DebuggerShell : IDisposable
    {
        internal const string Prepare = $"b() {{ {ComponentSupervisor.DebuggerDirectory}/{ShellProgram} \"$@\"; }}; ";

        private readonly OwnedFd _connection;

        internal DebuggerShell(DebuggerProcess debugger)
        {
            _connection = debugger.TakeConnection();
            Write(_connection, Encoding.UTF8.GetBytes($"{Prepare}\n"));
        }

        internal string Run(string command)
        {
            const string End = "<end>\n";
            Write(_connection, Encoding.UTF8.GetBytes($"{{ {command}; }} 2>&1; echo '<end>'\n"));
            var output = new List<byte>();
            while (!Encoding.UTF8.GetString([.. output]).EndsWith(End, StringComparison.Ordinal)) output.AddRange(Read(_connection, 1));
            return Encoding.UTF8.GetString([.. output])[..^End.Length].TrimEnd('\n');
        }

        public void Dispose() => _connection.Dispose();
    }
}
