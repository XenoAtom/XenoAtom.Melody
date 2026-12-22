// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Ipc;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Entry point for the confined V1b Melody sample application (<c>XenoAtom.Melody.DemoApp</c>).
/// </summary>
public static class Program
{
    /// <summary>
    /// Runs the confined demo app over its inherited <c>SOCK_SEQPACKET</c> capability FD,
    /// or runs host-safe verification when invoked with <c>--selftest-local</c>.
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        foreach (string arg in args)
        {
            if (string.Equals(arg, "--selftest-local", StringComparison.Ordinal))
            {
                bool ok = DemoAppClient.RunLocalSelfTest(out string summary);
                Console.WriteLine(summary);
                return ok ? 0 : 1;
            }
        }

        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Console.Error.WriteLine("XenoAtom.Melody.DemoApp requires Linux confinement or --selftest-local.");
            return 2;
        }

        int rawIpcFd = DemoAppClient.ResolveInheritedIpcFd(args);
        using var socketFd = new OwnedFd(rawIpcFd);
        using var channel = new SeqPacketChannel(socketFd);

        SandboxProbeTargets probeTargets = DemoAppClient.ResolveProbeTargets(args);
        Func<SandboxProbeResult> sandboxProbe =
            () => DemoAppClient.RunSandboxProbe(probeTargets, check => Console.Error.WriteLine($"Sandbox probe: {check}"));
        // .NET derives them from the cgroup of the app, which it finds through its own /proc and /sys/fs/cgroup.
        Console.Error.WriteLine($"Runtime limits: {Environment.ProcessorCount} CPUs, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20} MiB");
        TimeSpan timeout = TimeSpan.FromSeconds(10);
        DemoAppExecutionResult result = DemoAppClient.ResolveLiveSize(args) is { } size
            ? await DemoAppClient.RunProtocolSessionAsync(
                channel,
                sandboxProbe,
                timeout,
                width: size.Width,
                height: size.Height,
                liveSourceFactory: () => CreateLiveSource(size.Width, size.Height)).ConfigureAwait(false)
            : await DemoAppClient.RunProtocolSessionAsync(channel, sandboxProbe, timeout).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            Console.Error.WriteLine($"DemoApp failed: {result.Message}");
            return 1;
        }

        return 0;
    }

    private static IDemoFrameSource CreateLiveSource(int width, int height)
    {
        IDemoFrameSource source;
        try
        {
            source = new CubeFrameSource(width, height);
        }
        catch (Exception ex)
        {
            // The demo of the sandbox is still useful without any Vulkan driver
            Console.Error.WriteLine($"No Vulkan rendering: {ex.Message}");
            source = new PatternFrameSource(width, height);
        }
        Console.Error.WriteLine($"Rendering {width}x{height} frames: {source.Description}");
        return source;
    }
}
