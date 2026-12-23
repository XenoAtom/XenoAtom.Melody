// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Net;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// What <c>dotnet watch</c> tells <c>melody run</c>, in variables of the environment. It is made for the program that it wants to change, which runs somewhere else here: System gives them to the service.
/// </summary>
/// <param name="Agent">What the service needs, or <see langword="null"/> with <c>--no-hot-reload</c>. <c>dotnet watch</c> then ends the command for each new version.</param>
/// <param name="EndPoint">Where <c>dotnet watch</c> waits for the agent, on this PC.</param>
internal sealed record DotnetWatch(HotReloadAgent? Agent, IPEndPoint? EndPoint)
{
    private const string EndPointVariable = "DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT";

    /// <summary>Gets whether <c>dotnet watch</c> changes the code of the running service.</summary>
    [MemberNotNullWhen(true, nameof(Agent), nameof(EndPoint))]
    public bool HasHotReload => Agent is not null;

    /// <summary>Reads the variables.</summary>
    /// <param name="get">Gets the value of a variable.</param>
    /// <returns>What they say, or <see langword="null"/> when <c>dotnet watch</c> has not started this command.</returns>
    /// <exception cref="MelodyDeviceException">Their form is another one, as with an SDK that this version does not know.</exception>
    public static DotnetWatch? Find(Func<string, string?> get)
    {
        if (get("DOTNET_WATCH") != "1") return null;
        if (get(EndPointVariable) is not { Length: > 0 } endPoint) return new DotnetWatch(null, null);

        // The own hooks of a developer can come after the agent. They would run in this command and not in the service.
        string? agent = get("DOTNET_STARTUP_HOOKS")?.Split(Path.PathSeparator)[0];
        if (get("DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY") is not { Length: > 0 } key || !Path.IsPathFullyQualified(agent ?? "") || FindEndPoint(endPoint) is not { } address)
            throw new MelodyDeviceException($"'dotnet watch' wants to change the service while it runs, and this version of melody does not understand how: {EndPointVariable} is '{endPoint}'.",
                "Update the tool with 'dotnet tool update --global XenoAtom.Melody.Tool', or use 'dotnet watch --no-hot-reload'.");
        return new DotnetWatch(new HotReloadAgent(agent!, key), address);
    }

    /// <summary>Takes the address without asking for the name: <c>localhost</c> can also be <c>::1</c>, where <c>dotnet watch</c> does not listen.</summary>
    private static IPEndPoint? FindEndPoint(string text)
    {
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeWs) return null;
        return uri.Host == "localhost" ? new IPEndPoint(IPAddress.Loopback, uri.Port) : IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address) ? new IPEndPoint(address, uri.Port) : null;
    }
}
