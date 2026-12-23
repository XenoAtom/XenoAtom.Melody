// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService.Tests;

/// <summary>
/// Makes the kernel send all crashes to the coredump socket, as System does. The old setting comes back in every case, also when the test host dies: with a socket that nobody serves, each later crash
/// of the machine would hang.
/// </summary>
internal sealed class CorePattern : IDisposable
{
    private const string FilePath = "/proc/sys/kernel/core_pattern";

    private readonly string _previous = File.ReadAllText(FilePath).TrimEnd('\n');
    private readonly Process _guard;

    internal CorePattern()
    {
        // It ends with its input, which the kernel closes with the test host, or after a time that no test needs.
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardInput = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"read -t 100 line; printf %s \"$1\" > {FilePath}");
        start.ArgumentList.Add("guard");
        start.ArgumentList.Add(_previous);
        _guard = Process.Start(start)!;
        File.WriteAllText(FilePath, "@@" + CoreDumpSocket.SocketPath);
    }

    public void Dispose()
    {
        File.WriteAllText(FilePath, _previous);
        _guard.StandardInput.Close();
        _guard.WaitForExit(TimeSpan.FromSeconds(10));
        _guard.Dispose();
        Assert.AreEqual(_previous, File.ReadAllText(FilePath).TrimEnd('\n'));
    }
}
