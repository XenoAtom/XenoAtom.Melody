// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService;

/// <summary>
/// The log service. System starts it with a control socket and the kernel log, and starts it again if it fails.
/// </summary>
public static class Program
{
    /// <summary>
    /// Runs the service with the arguments <c>directory boot-id kernel-release maximum-MiB kernel-log-copies</c>.
    /// </summary>
    public static int Main(string[] args)
    {
        if (args.Length != 5 || !int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out int maxMiB) || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Console.Error.WriteLine("melody-log: only System starts the log service.");
            return 2;
        }

        try
        {
            using var store = new LogStore(new LogStoreOptions(args[0], LogStoreOptions.LimitToFileSystem(args[0], maxMiB * 1024L * 1024), args[1], args[2], CopyDirectory: args[4]));
            store.AddOwn(LogLevel.Info, "The log service started.");
            using var server = new LogServer(store, new OwnedFd(LogServiceProtocol.ControlFd), new OwnedFd(LogServiceProtocol.KernelLogFd));
            server.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"melody-log: {ex}");
            return 1;
        }
    }
}
