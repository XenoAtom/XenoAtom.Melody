// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Tests;

/// <summary>Remembers the modules of the kernel, and unloads the new ones at the end. Other tests of this machine begin without them.</summary>
internal sealed class LoadedModules : IDisposable
{
    private readonly string[] _before = Read();

    public void Dispose()
    {
        // The newest one is first, so what uses a module goes before it.
        foreach (string module in Read().Except(_before)) SandboxMachine.Shell($"rmmod {module}");
    }

    private static string[] Read() => OperatingSystem.IsLinux() ? [.. File.ReadLines("/proc/modules").Select(static line => line.Split(' ')[0])] : [];
}
