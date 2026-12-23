// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Remote;

/// <summary>What a developer needs in the process of a service that is deployed.</summary>
public sealed record DevelopmentOptions
{
    /// <summary>Gets what changes the code of the process, or <see langword="null"/> without Hot Reload. The service then waits up to 5 seconds until a tunnel of the kind <see cref="TunnelKind.HotReload"/> is open.</summary>
    public HotReloadAgent? HotReload { get; init; }
}

/// <summary>The agent of Hot Reload, as <c>dotnet watch</c> names it to a program that it starts.</summary>
/// <param name="Path">The library on this PC. It is sent with the service.</param>
/// <param name="Key">The public key of <c>dotnet watch</c>, as Base64.</param>
public sealed record HotReloadAgent(string Path, string Key);

// What a tool needs that a developer runs again and again.
public sealed partial class MelodyDevice
{
    /// <summary>The folder of the agent among the files of the service.</summary>
    private const string HotReloadFolder = "hot-reload";

    /// <summary>Reads the id of a service from the output of its build.</summary>
    /// <param name="folder">The output of the build, with its <c>service.json</c>.</param>
    /// <returns>The id.</returns>
    /// <exception cref="MelodyDeviceException">The folder has no service.</exception>
    public static string GetServiceId(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return ReadManifest(folder).Id;
    }

    /// <summary>Deploys a service as <see cref="DeployAsync(string, Action{DeploymentState}?, CancellationToken)"/> does, with what a developer needs in its process. Only its first process has it.</summary>
    /// <param name="folder">The output of the build of a service, with its <c>service.json</c>.</param>
    /// <param name="development">What the developer needs.</param>
    /// <param name="onState">Is told each state of the deployment, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A deployment that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">The deployment could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<DeploymentState> DeployAsync(string folder, DevelopmentOptions development, Action<DeploymentState>? onState = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(development);
        return DeployServiceAsync(folder, development, onState, cancellationToken);
    }

    /// <summary>Removes the deployed version of a service after a time, unless another one is deployed before. The machine does it by itself, so the PC can go away.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="time">The time, from one second to one hour.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine knows it.</returns>
    /// <exception cref="JsonRpcException">No version of this service is deployed, or the machine does not answer.</exception>
    public Task UndeployLaterAsync(string service, TimeSpan time, CancellationToken cancellationToken = default) => Open<IDeploy>().RemoveLaterAsync(service, (int)Math.Ceiling(time.TotalSeconds), cancellationToken);

    /// <summary>Adds the agent to the files of a service.</summary>
    /// <returns>The files, and how the service starts with them.</returns>
    private static ((string Path, RemoteFile File)[] Files, DevelopmentLaunch? Launch) AddDevelopment((string Path, RemoteFile File)[] files, DevelopmentOptions? development)
    {
        if (development?.HotReload is not { } hotReload) return (files, null);
        string agent = $"{HotReloadFolder}/{Path.GetFileName(hotReload.Path)}";
        try
        {
            return ([.. files, (agent, new RemoteFile(File.ReadAllBytes(hotReload.Path)))], new DevelopmentLaunch(HotReload: new HotReloadSettings(agent, hotReload.Key)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MelodyDeviceException($"The agent of Hot Reload cannot be read: {exception.Message}", "It belongs to the SDK of .NET. 'dotnet watch --no-hot-reload' works without it.", exception);
        }
    }
}
