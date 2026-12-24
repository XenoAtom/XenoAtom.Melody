// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>A package that the machine has got and checked, and not installed.</summary>
/// <param name="Sha256">The SHA-256 of its file, for <see cref="MelodyDevice.InstallPackageAsync"/>.</param>
/// <param name="Check">What it is, what it asks for, and why it cannot be installed.</param>
public sealed record PackageCandidate(string Sha256, PackageCheck Check);

/// <summary>What a change of the packages or of the system does now.</summary>
/// <param name="Step">The step, such as <see cref="UpdateSteps.Writing"/>.</param>
/// <param name="Percent">How much of this step is done, from 0 to 100.</param>
public sealed record UpdateProgress(string Step, int Percent)
{
    /// <summary>Gets what a person should know before the machine changes, or <see langword="null"/>.</summary>
    public string? Warning { get; init; }
}

public sealed partial class MelodyDevice
{
    /// <summary>The contract behind packages and images. A small image can be without it.</summary>
    private const string UpdateContract = "melody.update";

    /// <summary>Gets the installed packages.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The packages, sorted by their id, also those that do not run.</returns>
    /// <exception cref="MelodyDeviceException">The machine has no packages, or does not know them.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<InstalledPackage[]> ListPackagesAsync(CancellationToken cancellationToken = default) => AskUpdateAsync(update => update.ListPackagesAsync(cancellationToken), cancellationToken);

    /// <summary>Sends a package to the machine, which tells what it is and what it asks for. Nothing is installed.</summary>
    /// <param name="path">The <c>.nupkg</c> file.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The package. Its <see cref="PackageCheck.Rights"/> are for a person, who accepts them or not.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="MelodyDeviceException">The machine does not accept the file, or somebody else has claimed the machine.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task<PackageCandidate> CheckPackageAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var file = new RemoteFile(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        await SendAsync([file], cancellationToken).ConfigureAwait(false);
        return new PackageCandidate(file.Sha256, await AskUpdateAsync(update => update.CheckPackageAsync(file.Sha256, cancellationToken), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Installs a package that <see cref="CheckPackageAsync"/> has sent. When it does not work, the version from before comes back.</summary>
    /// <param name="sha256">Its <see cref="PackageCandidate.Sha256"/>.</param>
    /// <param name="accepted">The names of the rights that a person has accepted.</param>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. An installation that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">The installation could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<UpdateState> InstallPackageAsync(string sha256, IReadOnlyCollection<string> accepted, Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sha256);
        ArgumentNullException.ThrowIfNull(accepted);
        return ChangePackagesAsync(update => update.InstallPackageAsync(sha256, [.. accepted], cancellationToken), onProgress, cancellationToken);
    }

    /// <summary>Removes a package. A service of the image that it has replaced runs again.</summary>
    /// <param name="package">Its id.</param>
    /// <param name="deleteState">Whether the data of its service is deleted too. Nothing brings it back.</param>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. A removal that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">The package is not installed, the removal could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<UpdateState> RemovePackageAsync(string package, bool deleteState = false, Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);
        return ChangePackagesAsync(update => update.RemovePackageAsync(package, deleteState, cancellationToken), onProgress, cancellationToken);
    }

    /// <summary>Takes the last installation or removal of a package back, and with each further call the one before. The data of the services stays as it is.</summary>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. An undo that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">There is nothing to take back, the undo could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<UpdateState> UndoPackagesAsync(Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default) =>
        ChangePackagesAsync(update => update.UndoAsync(cancellationToken), onProgress, cancellationToken);

    private async Task<UpdateState> ChangePackagesAsync(Func<IUpdate, Task<int>> start, Action<UpdateProgress>? onProgress, CancellationToken cancellationToken)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        int operation = await AskUpdateAsync(start, cancellationToken).ConfigureAwait(false);
        if (await FollowUpdateAsync(operation, s_maxAbsence, state => onProgress?.Invoke(new UpdateProgress(state.Step, state.Percent)), cancellationToken).ConfigureAwait(false) is { } last) return last;

        // The answer comes when the service has started what is stored.
        InstalledPackage[] packages = await ListPackagesAsync(cancellationToken).ConfigureAwait(false);
        string list = packages.Length == 0 ? "No package is installed now" : $"Installed are now: {string.Join(", ", packages.Select(static package => $"{package.Id} {package.Version}"))}";
        throw new MelodyDeviceException($"{Name} no longer knows the operation {operation}, because {UpdateContract} has started again. {list}.",
            $"When this is not what you want, do it again. 'melody packages --device {Name}' shows what does not run, and 'melody services log {UpdateContract} --device {Name}' tells what has happened.");
    }

    /// <summary>Follows an operation of <c>melody.update</c> until its end or until the machine restarts, also when the connection breaks on the way, and tells it that this PC is still there.</summary>
    /// <returns>The last state, or <see langword="null"/> when the service has started again and no longer knows the operation.</returns>
    private async Task<UpdateState?> FollowUpdateAsync(int operation, TimeSpan maxAbsence, Action<UpdateState> onState, CancellationToken cancellationToken)
    {
        long lastSeen = TimeProvider.System.GetTimestamp();
        while (true)
        {
            JsonRpcException? failure = null;
            try
            {
                await foreach (UpdateState state in Open<IUpdate>().WatchAsync(operation, cancellationToken).ConfigureAwait(false))
                {
                    lastSeen = TimeProvider.System.GetTimestamp();
                    onState(state);
                    if (state.Result != DeploymentResult.Running || state.Step == UpdateSteps.Restarting) return state;
                    if (!state.NeedsConfirmation) continue;
                    // The new connection is the proof that this PC still gets in.
                    await using var device = new MelodyDevice(Device, _key, _options);
                    await device.Open<IUpdate>().ConfirmAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (JsonRpcException exception) when (IsLost(exception))
            {
                failure = exception; // A package can change what connects both sides.
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
            {
                return null;
            }

            if (TimeProvider.System.GetElapsedTime(lastSeen) > maxAbsence)
            {
                throw new MelodyDeviceException($"The connection to {Name} has not come back during the operation {operation}: {_link.LastFailure ?? "the operation does not end"}. The machine takes a change back that nobody confirms.",
                    $"Try 'melody packages --device {Name}' in a minute.", failure);
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Calls <c>melody.update</c>. Its errors tell a person what to do, so they stay as they are.</summary>
    private async Task<T> AskUpdateAsync<T>(Func<IUpdate, Task<T>> call, CancellationToken cancellationToken)
    {
        try
        {
            return await call(Open<IUpdate>()).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code is UpdateErrorCodes.Busy or UpdateErrorCodes.Refused or UpdateErrorCodes.NoDisk || (exception.Code == JsonRpcErrorCodes.WrongState && Device.IsPossible))
        {
            throw new MelodyDeviceException(exception.Message, $"Nothing was changed. 'melody services --device {Name}' shows what runs.", exception);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            if (await HasUpdateAsync(cancellationToken).ConfigureAwait(false)) throw new MelodyDeviceException(exception.Message, $"'melody packages --device {Name}' lists the installed packages.", exception);
            throw new MelodyDeviceException($"{Name} has no {UpdateContract}, so it can neither install a package nor another image.", $"Its image was built without this service. 'melody contracts --device {Name}' lists what it offers.", exception);
        }
    }

    /// <summary>Finds out whether an error comes from the service, or tells that there is none.</summary>
    private async Task<bool> HasUpdateAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await Open<IServices>().ListContractsAsync(cancellationToken).ConfigureAwait(false)).Any(static contract => contract.Name == UpdateContract);
        }
        catch (JsonRpcException)
        {
            return true; // The first error tells more.
        }
    }
}
