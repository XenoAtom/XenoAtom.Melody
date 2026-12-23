// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>Asks a command to end, as the terminal does.</summary>
internal static partial class TerminalKey
{
    /// <summary>Prepares a command for <see cref="PressCtrlC"/>.</summary>
    internal static void Prepare(ProcessStartInfo start)
    {
        if (OperatingSystem.IsWindows()) start.CreateNewProcessGroup = true;
    }

    /// <summary>Presses the key for a command and what it has started.</summary>
    /// <param name="process">The process.</param>
    /// <param name="isStarter">Whether the command is a child of the process, as with <c>dotnet run</c>, or <see langword="false"/> when it is the process itself.</param>
    /// <remarks>
    /// On Windows it is Ctrl+Break, because Ctrl+C reaches the tests too. A <c>dotnet run</c> that has built the project before, and that a test has started, ends at Ctrl+Break at once
    /// and takes the command with it. Ctrl+C does not do that. So a test builds first, and then uses <c>--no-build</c>.
    /// </remarks>
    internal static void PressCtrlC(Process process, bool isStarter = true)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint CtrlBreak = 1;
            if (!GenerateConsoleCtrlEvent(CtrlBreak, (uint)process.Id)) throw new InvalidOperationException($"The console refuses Ctrl+Break: {Marshal.GetLastPInvokeErrorMessage()}");
            return;
        }
        using Process kill = isStarter ? Process.Start("pkill", ["-INT", "-P", $"{process.Id}"]) : Process.Start("kill", ["-INT", $"{process.Id}"]);
        kill.WaitForExit();
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroup);
}
