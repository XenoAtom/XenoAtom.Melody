// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

// What a service gets in addition during development. Everything here needs ServiceLaunchSpec.Development, which no service of the image has by itself.
public sealed partial class ComponentSupervisor
{
    /// <summary>The directory with the folder of each service in which .NET creates the socket for profilers and the pipes for a debugger.</summary>
    internal const string DiagnosticsDirectory = "/run/melody/diagnostics";

    private const int MaxHotReloadKeyLength = 4096;

    /// <summary>Builds all variables of the process of a service.</summary>
    /// <param name="spec">The service.</param>
    /// <param name="hotReloadPort">The port of <see cref="SandboxAccess"/> for Hot Reload, or 0 without it.</param>
    /// <exception cref="ArgumentException">The settings for Hot Reload are not valid.</exception>
    /// <exception cref="UnauthorizedAccessException">A variable is not allowed.</exception>
    internal static IReadOnlyList<string> BuildServiceEnvironment(ServiceLaunchSpec spec, ushort hotReloadPort)
    {
        IReadOnlyList<string> environment = EnvironmentAllowlist.Build(CreateServiceVariables(spec));
        if (spec.Development is not { } development) return environment;

        // They are written here and nowhere else, so the allowlist still refuses them from everybody.
        var own = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_EnableDiagnostics"] = "1",
            ["TMPDIR"] = GetDiagnosticsFolder(spec),
        };
        if (development.HotReload is { } hotReload)
        {
            // A colon would name a second library.
            if (!ServiceEntry.IsValidPath(hotReload.Agent) || hotReload.Agent[0] == '/' || hotReload.Agent.Contains(':') || !hotReload.Agent.EndsWith(".dll", StringComparison.Ordinal))
                throw new ArgumentException($"'{hotReload.Agent}' is not the path of a library of {spec.Id}.", nameof(spec));
            if (hotReload.Key is not { Length: > 0 and <= MaxHotReloadKeyLength } key || !key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
                throw new ArgumentException("The key for Hot Reload is not Base64.", nameof(spec));
            own["DOTNET_STARTUP_HOOKS"] = $"{GetServiceFolder(spec)}/{hotReload.Agent}";
            own["DOTNET_MODIFIABLE_ASSEMBLIES"] = "debug";
            own["DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT"] = string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{hotReloadPort}");
            own["DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY"] = key;
        }
        return [.. environment.Where(variable => !own.ContainsKey(variable[..variable.IndexOf('=')])).Concat(own.Select(static variable => $"{variable.Key}={variable.Value}")).Order(StringComparer.Ordinal)];
    }

    /// <summary>Prepares what development opens: the folder for diagnostics as a mount of the service, and the network with the port for Hot Reload.</summary>
    /// <param name="spec">The service, with <see cref="ServiceLaunchSpec.Development"/>.</param>
    /// <param name="mounts">Gets the folder.</param>
    /// <param name="network">The network in which the process has to start, or <see langword="null"/> when it is the usual one. The caller disposes it after the start.</param>
    /// <returns>The way for System into the sandbox.</returns>
    private static SandboxAccess OpenDevelopment(ServiceLaunchSpec spec, List<ViewMount> mounts, out NetworkNamespace? network)
    {
        network = null;
        OwnedFd diagnostics = AddDiagnosticsFolder(spec, mounts);
        OwnedFd? listener = null;
        try
        {
            if (spec.Development!.HotReload is not null)
            {
                // A service with the network of the machine is there already. For another one, its empty network has to exist before the process, so that somebody listens in it.
                if (spec.Rights.Network is null) network = NetworkNamespace.Create();
                listener = (network is null ? LoopbackSocket.Listen() : network.Run(static () => LoopbackSocket.Listen())).ThrowIfError("listen for Hot Reload");
            }
            return new SandboxAccess(diagnostics, listener, spec.Rights.Network is null ? null : spec.Rights.UserId);
        }
        catch
        {
            diagnostics.Dispose();
            listener?.Dispose();
            network?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Adds the folder in which .NET creates its socket and its pipes. As the folder for crash reports it is a file system of its own for each process: System reaches it through its descriptor, and
    /// nothing of it is left after the process, however that ends.
    /// </summary>
    private static OwnedFd AddDiagnosticsFolder(ServiceLaunchSpec spec, List<ViewMount> mounts)
    {
        // It is also the folder of the service for temporary files, so it has the size of /tmp.
        OwnedFd tree = CreateTemporaryFiles(spec.Rights);
        mounts.Add(new ViewMount(GetDiagnosticsFolder(spec), tree, MapDirectoryRightsToLandlock(DirectoryRights.ReadWrite) | LandlockAccessFs.MakeSock | LandlockAccessFs.MakeFifo));
        return OpenRoot(tree, "open the folder for diagnostics");
    }

    private static string GetDiagnosticsFolder(ServiceLaunchSpec spec) => $"{DiagnosticsDirectory}/{spec.Id}";
}
