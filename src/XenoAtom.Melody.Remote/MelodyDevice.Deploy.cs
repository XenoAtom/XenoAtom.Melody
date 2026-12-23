// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Remote;

public sealed partial class MelodyDevice
{
    /// <summary>The largest message is 64 KiB. The rest is for what is around the request.</summary>
    private const int MaxRequestLength = 60 * 1024;

    /// <summary>How long the machine can be away while it replaces a service. System waits 30 seconds for the PC, and the old version needs time to start again.</summary>
    private static readonly TimeSpan s_maxAbsence = TimeSpan.FromSeconds(90);

    /// <summary>The same for System. The old one has 15 seconds to end, PID 1 waits up to 90 seconds for the new one, and then the old one starts again.</summary>
    private static readonly TimeSpan s_maxAbsenceOfSystem = TimeSpan.FromSeconds(150);

    /// <summary>
    /// Starts the version of a service or of System that was just built, in place of the one that runs. When the new version does not work, the one from before comes back. A service lives in memory:
    /// the next start of the machine has the installed version again. System stays, with all services of its image.
    /// </summary>
    /// <param name="folder">The output of the build of a service, with its <c>service.json</c>, or the one of the builder command <c>generation</c>.</param>
    /// <param name="onState">Is told each state of the deployment, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A deployment that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">The deployment could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<DeploymentState> DeployAsync(string folder, Action<DeploymentState>? onState = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return FindGeneration(folder) is { } generation
            ? DeployAsync(DeploymentKind.Generation, generation, ReadGeneration(folder, generation), launch: null, onState, cancellationToken)
            : DeployServiceAsync(folder, development: null, onState, cancellationToken);
    }

    private async Task<DeploymentState> DeployServiceAsync(string folder, DevelopmentOptions? development, Action<DeploymentState>? onState, CancellationToken cancellationToken)
    {
        ServiceManifest manifest = ReadManifest(folder);
        DeviceInfo info = await Open<IDevlink>().GetDeviceAsync(cancellationToken).ConfigureAwait(false);
        List<ModuleFile> files;
        try
        {
            var framework = new ModuleFramework(info.Framework, info.FrameworkVersion, info.Assemblies.ToDictionary(static assembly => assembly.File, static assembly => assembly.Sha256, StringComparer.OrdinalIgnoreCase));
            files = ModuleFiles.Read(folder, manifest.Entry, framework, new ModuleReadOptions { ReplacesFramework = true, IncludesSymbols = true });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw new MelodyDeviceException($"The service {manifest.Id} cannot be deployed: {exception.Message}", $"Build it again with 'dotnet build', and deploy the folder with its {ServiceManifest.FileName}.", exception);
        }
        ((string, RemoteFile)[] all, DevelopmentLaunch? launch) = AddDevelopment([.. files.Select(static file => (file.Path, new RemoteFile(file.Content)))], development);
        return await DeployAsync(DeploymentKind.Service, manifest.Id, all, launch, onState, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the deployed version of a service. The installed version comes back.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="onState">Is told each state of the deployment, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A deployment that has begun goes on.</param>
    /// <returns>The last state.</returns>
    /// <exception cref="MelodyDeviceException">The deployment could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer, or no version of this service is deployed.</exception>
    public async Task<DeploymentState> UndeployAsync(string service, Action<DeploymentState>? onState = null, CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        return await FollowAsync(await Open<IDeploy>().RemoveAsync(service, cancellationToken).ConfigureAwait(false), s_maxAbsence, onState, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the version that a deployment has brought, unless another one has replaced it. The installed version comes back.</summary>
    /// <param name="deployment">The <see cref="DeploymentState.Id"/> of the deployment.</param>
    /// <param name="onState">Is told each state of the removal, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A removal that has begun goes on.</param>
    /// <returns>The last state.</returns>
    /// <exception cref="MelodyDeviceException">The removal could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer, or, with <see cref="JsonRpcErrorCodes.NotFound"/>, the version is not there any more.</exception>
    public async Task<DeploymentState> UndeployAsync(int deployment, Action<DeploymentState>? onState = null, CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        return await FollowAsync(await Open<IDeploy>().RemoveDeploymentAsync(deployment, cancellationToken).ConfigureAwait(false), s_maxAbsence, onState, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds what the builder command <c>generation</c> has written.</summary>
    /// <returns>The id of the generation, or <see langword="null"/>.</returns>
    private static string? FindGeneration(string folder)
    {
        string bin = Path.Combine(folder, "bin");
        string[] generations = Directory.Exists(bin) ? Directory.GetDirectories(bin, GenerationStore.GenerationPrefix + "*") : [];
        return generations.Length switch
        {
            0 => null,
            1 => Path.GetFileName(generations[0])[GenerationStore.GenerationPrefix.Length..],
            _ => throw new MelodyDeviceException($"'{folder}' has {generations.Length} generations of System.", "Delete the folder and build it again with the builder command 'generation'."),
        };
    }

    private static (string Path, RemoteFile File)[] ReadGeneration(string folder, string id)
    {
        try
        {
            return [.. ((string[])[$"bin/{GenerationStore.GenerationPrefix}{id}", $"shared/{MelodySharedFrameworkInfo.DefaultFrameworkName}"])
                .SelectMany(part => Directory.EnumerateFiles(Path.Combine(folder, part), "*", SearchOption.AllDirectories))
                .Select(file => (Path.GetRelativePath(folder, file).Replace('\\', '/'), new RemoteFile(File.ReadAllBytes(file))))];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MelodyDeviceException($"The generation '{id}' cannot be read: {exception.Message}", "Build it again with the builder command 'generation'.", exception);
        }
    }

    /// <summary>Reads what a service or an app says about itself in the output of its build.</summary>
    /// <param name="folder">The output of the build, with its <c>service.json</c>.</param>
    /// <returns>Its manifest.</returns>
    /// <exception cref="MelodyDeviceException">The folder has no service.</exception>
    public static ServiceManifest ReadManifest(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        string path = Path.Combine(folder, ServiceManifest.FileName);
        try
        {
            return ServiceManifest.Parse(File.ReadAllBytes(path));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new MelodyDeviceException(File.Exists(path) ? $"{path} cannot be read: {exception.Message}" : $"'{folder}' has no {ServiceManifest.FileName}, so it is not the output of a service.",
                "Give the folder with the output of a service, such as bin/Debug/net11.0. Its project has <OutputType>MelodyService</OutputType> and uses the XenoAtom.Melody.Sdk.", exception);
        }
    }

    private async Task<DeploymentState> DeployAsync(DeploymentKind kind, string id, (string Path, RemoteFile File)[] files, DevelopmentLaunch? launch, Action<DeploymentState>? onState, CancellationToken cancellationToken)
    {
        var request = new DeploymentRequest(kind, id, [.. files.Select(static file => new DeployedFile(file.Path, file.File.Sha256, file.File.Length))], _options.Owner) { Launch = launch };
        int length = JsonSerializer.SerializeToUtf8Bytes(request, DeployJson.Default.DeploymentRequest).Length;
        if (length > MaxRequestLength)
        {
            throw new MelodyDeviceException($"{id} has {files.Length} files, and their list is too long: {length / 1024} KiB. The machine takes a list of {MaxRequestLength / 1024} KiB, which are about 400 files.",
                "Put small files into an assembly, as embedded resources, or remove from the output what is not needed.");
        }

        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        IDeploy deploy = Open<IDeploy>();
        for (int i = 1; ; i++)
        {
            await SendAsync([.. files.Select(static file => file.File)], cancellationToken).ConfigureAwait(false);
            try
            {
                int deployment = await deploy.StartAsync(request, cancellationToken).ConfigureAwait(false);
                return await FollowAsync(deployment, kind == DeploymentKind.Generation ? s_maxAbsenceOfSystem : s_maxAbsence, onState, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound && i < MaxAttempts)
            {
                // The machine needed the space of a file meanwhile.
            }
        }
    }

    /// <summary>Follows a deployment until its end, also when the connection breaks on the way, and tells System that this PC is still there.</summary>
    private async Task<DeploymentState> FollowAsync(int deployment, TimeSpan maxAbsence, Action<DeploymentState>? onState, CancellationToken cancellationToken)
    {
        long lastSeen = TimeProvider.System.GetTimestamp();
        while (true)
        {
            JsonRpcException? failure = null;
            try
            {
                await foreach (DeploymentState state in Open<IDeploy>().WatchAsync(deployment, cancellationToken).ConfigureAwait(false))
                {
                    lastSeen = TimeProvider.System.GetTimestamp();
                    onState?.Invoke(state);
                    if (state.Result != DeploymentResult.Running) return state;
                    if (state.NeedsConfirmation) await ConfirmAsync(deployment, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded)
            {
                // The deployed service can be the one that connects both sides, or the machine starts its new System.
                failure = exception;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
            {
                throw new MelodyDeviceException($"{Name} no longer knows deployment {deployment}. System may have restarted or discarded its older deployment records; the deployment's outcome is unknown.",
                    $"'melody services --device {Name}' shows what runs now, 'melody boot --device {Name}' shows how it started, and 'melody crashes --device {Name}' lists the crashes. Check them before deploying again.", exception);
            }

            if (TimeProvider.System.GetElapsedTime(lastSeen) > maxAbsence)
            {
                throw new MelodyDeviceException($"The connection to {Name} has not come back during the deployment {deployment}: {_link.LastFailure ?? "the deployment does not end"}. System undoes a deployment that nobody confirms.",
                    $"Try 'melody devices' in a minute. {(Device.Vm is null ? "Otherwise start the machine again, which brings the installed version back." : $"Otherwise 'melody vm reset --device {Name}' brings the installed version back.")}", failure);
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Proves with a new connection that this PC still gets in.</summary>
    private async Task ConfirmAsync(int deployment, CancellationToken cancellationToken)
    {
        await using var device = new MelodyDevice(Device, _key, _options);
        try
        {
            await device.Open<IDeploy>().ConfirmAsync(deployment, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code == DeployErrorCodes.Undone)
        {
            // Too late. The next state tells it.
        }
    }
}
