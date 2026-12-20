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

        DemoAppExecutionResult result = await DemoAppClient.RunProtocolSessionAsync(
            channel,
            TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            Console.Error.WriteLine($"DemoApp failed: {result.Message}");
            return 1;
        }

        return 0;
    }
}
