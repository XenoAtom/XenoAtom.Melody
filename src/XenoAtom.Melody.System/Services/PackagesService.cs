// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The side of System for <c>melody.update</c>: runs the installed packages and writes the other copy of the system. It believes nothing that it can check itself, because a package could have taken
/// <c>melody.update</c> over: it computes the plan and the rights of each set, and checks the signature of an image again. On the loop.
/// </summary>
internal sealed class PackagesService : IPackages
{
    private static readonly Logger Log = LogManager.GetLogger("packages");

    private readonly DeploymentManager _deployments;
    private readonly DeploymentPlan _image;
    private readonly IPackagesMachine _machine;
    private readonly string? _refusal;
    private readonly Func<bool> _isStrict;
    private readonly TaskCompletionSource _trialConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _busy;
    private bool _hasOrderedTrial;

    /// <summary>Creates the service.</summary>
    /// <param name="deployments">Applies a set.</param>
    /// <param name="image">The plan and the policy of the image, without packages.</param>
    /// <param name="machine">The disk and the firmware.</param>
    /// <param name="refusal">Why no package runs in this mode, or <see langword="null"/> in the normal system.</param>
    /// <param name="isStrict">Gets whether the paired PC is refused, as in a release image: the setting <c>melody.update:strict</c>.</param>
    internal PackagesService(DeploymentManager deployments, DeploymentPlan image, IPackagesMachine machine, string? refusal, Func<bool> isStrict)
    {
        _deployments = deployments;
        _image = image;
        _machine = machine;
        _refusal = refusal ?? (machine.IsStored ? null : "The machine runs without its disk, so the packages are not there. Repair or prepare the disk in the rescue mode.");
        _isStrict = isStrict;
        if (machine.WaitingTrial is null) _trialConfirmed.SetResult();
    }

    /// <summary>
    /// Gets a task that ends when PID 1 may learn that this copy of the system works: at once, or, for a copy on trial that waits for the PC, after <see cref="ConfirmAsync"/>. Without it, PID 1 goes
    /// back to the other copy by itself. From any thread.
    /// </summary>
    internal Task CanBeReady => _trialConfirmed.Task;

    /// <inheritdoc />
    public Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new PackagesInfo(_image.Policy.Trust, _image.Plan.IsDevelopment, _refusal is null, _machine.IsStored, _deployments.Packages.LeftOut));

    /// <inheritdoc />
    public async Task<PackageSetCheck> CheckAsync(PackageSet set, string? package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.FindProblem() is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The set is not valid: {problem}");
        PackageEntry? entry = package is null ? null : Array.Find(set.Packages, other => other.Id == package) ?? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The set has no package '{package}'.");
        PackagePlan plan = await CreateAsync(set, package);

        // The named package, and those that run now and would not any more.
        PackagePlan running = _deployments.Packages;
        string[] errors = [.. plan.LeftOut.Where(left => left.Id == package || (Array.Exists(running.Set.Packages, other => other.Id == left.Id) && !Array.Exists(running.LeftOut, other => other.Id == left.Id)))
            .Select(static left => left.Reason)];
        RequestedRight[] rights = entry is null ? [] : [.. plan.Rights.GetValueOrDefault(entry.Id, []).Select(right => new RequestedRight(right.Name, right.Level, right.Description, RightLevels.NeedsAcceptance(right, entry.Accepted)))];
        return new PackageSetCheck(rights, package is null ? null : _image.Plan.Find(package)?.Manifest.Version, errors);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DeploymentState> ApplyAsync(PackageSet set, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (_refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, _refusal);
        string owner = ServiceCaller.Current.Component;
        if (set.FindProblem() is { } problem) throw new JsonRpcException(PackagesErrorCodes.Refused, $"The set is not valid: {problem}");
        PackagePlan plan = await CreateAsync(set, null);
        Watched<DeploymentState> state = _deployments.Apply(plan, owner);
        await foreach (DeploymentState value in state.WatchAsync(cancellationToken))
        {
            yield return value;
            if (value.Result != DeploymentResult.Running) yield break;
        }
    }

    /// <inheritdoc />
    public async Task DeleteStateAsync(string package, int user, CancellationToken cancellationToken = default)
    {
        if (!ServiceName.IsValid(package)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{package}' is not the id of a service. It needs {ServiceName.Rule}.");
        if (user is < PackageEntry.FirstUser or > PackageEntry.LastUser)
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The user {user} is not one of a package. Those are from {PackageEntry.FirstUser} to {PackageEntry.LastUser}.");

        // Outside of the normal system, the packages are not known. And a set that is tried can have this package, before it runs for good.
        if (_refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, _refusal);
        if (_deployments.Busy is { } running) throw new JsonRpcException(PackagesErrorCodes.Busy, running);

        // The data of a service that is there belongs to it, also when the user is another one: also of one that the PC has deployed.
        if (_image.Plan.Find(package) is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{package} is a service of the image, so its data stays.");
        if (_deployments.Current.Plan.Find(package) is not null || Array.Exists(_deployments.Packages.Set.Packages, other => other.Id == package))
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{package} is there, so its data stays. Remove the package first.");
        try
        {
            if (await Task.Run(() => _machine.DeleteState(package, user), CancellationToken.None)) Log.Info($"The data of the removed package {package} is deleted.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The data of {package} cannot be deleted: {exception.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<SystemVersions> GetCopiesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            SystemVersions copies = await Task.Run(_machine.GetCopies, CancellationToken.None);

            // The trial that this System has ordered has not begun. The PC has confirmed the one that runs.
            return copies.LastTrial is not { } trial ? copies : copies with { LastTrial = trial with { HasFailed = trial.HasFailed && !_hasOrderedTrial, WaitsForPc = trial.WaitsForPc && !_trialConfirmed.Task.IsCompleted } };
        }
        catch (Exception exception) when (exception is IOException or LinuxException or InvalidDataException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The copies of the system cannot be read: {exception.Message}");
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<CopyProgress> WriteOtherCopyAsync(string imageJson, string? signature, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // The descriptors belong to this call until the machine takes them, also when another argument is missing.
        SystemImageInfo image;
        try
        {
            if (imageJson is null || os is null || kernel is null || initramfs is null) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "An image needs its image.json and its three files.");
            image = Check(imageJson, signature);
            ThrowIfBusy();
        }
        catch
        {
            os?.Dispose();
            kernel?.Dispose();
            initramfs?.Dispose();
            throw;
        }

        _busy = $"The copy of the system is written with the image {image.Version} ({image.Generation}).";
        Channel<CopyProgress> progress = Channel.CreateUnbounded<CopyProgress>(new UnboundedChannelOptions { SingleReader = true });
        progress.Writer.TryWrite(new CopyProgress(UpdateSteps.Checking, 0));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task written = WriteAsync();
        try
        {
            await foreach (CopyProgress value in progress.Reader.ReadAllAsync(cancellationToken)) yield return value;
        }
        finally
        {
            // A caller that stops reading stops the copy, and the call ends with it: nothing writes after it, and the next call is not refused as busy.
            stop.Cancel();
            await written.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
        await written;
        yield return new CopyProgress(UpdateSteps.Done, 100);

        async Task WriteAsync()
        {
            Log.Info($"The other copy of the system is written with the image {image.Version} ({image.Generation}).");
            bool hasChanged = false;
            try
            {
                await _machine.WriteOtherAsync(image, os, kernel, initramfs, step =>
                {
                    hasChanged = step != SystemCopyStep.Checked;
                    CopyProgress? next = step switch
                    {
                        SystemCopyStep.Checked => new CopyProgress(UpdateSteps.Writing, 0),
                        SystemCopyStep.Written => new CopyProgress(UpdateSteps.Verifying, 0),
                        SystemCopyStep.Verified => new CopyProgress(UpdateSteps.Verifying, 100),
                        _ => null,
                    };
                    if (next is not null) progress.Writer.TryWrite(next);
                    return Task.CompletedTask;
                }, stop.Token);
            }
            catch (InvalidOperationException exception)
            {
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, exception.Message);
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException && !hasChanged)
            {
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The image does not fit this machine: {exception.Message}");
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or LinuxException or ArgumentException)
            {
                Log.Error(exception, "The other copy of the system was not written completely.");
                throw new JsonRpcException(PackagesErrorCodes.CopyFailed, $"The other copy of the system was not written completely, so it cannot start: {exception.Message} Try again.");
            }
            finally
            {
                _busy = null;
                progress.Writer.TryComplete();
            }
        }
    }

    /// <summary>Checks the signature before anything else of the image is read, because melody.update could have been taken over. Then it reads the description.</summary>
    private SystemImageInfo Check(string imageJson, string? signature)
    {
        byte[] json = Encoding.UTF8.GetBytes(imageJson);
        if (!ImageSignature.Verify(json, signature, _image.Policy.Trust.ImageKeys, out string? problem) && (signature is not null || !_image.Plan.IsDevelopment || _isStrict()))
            throw new JsonRpcException(PackagesErrorCodes.Refused, $"This machine does not accept the image: {problem}");
        try
        {
            return SystemImageInfo.Parse(json);
        }
        catch (InvalidDataException exception)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The image cannot be installed: {exception.Message}");
        }
    }

    /// <inheritdoc />
    public async Task TryOtherCopyAsync(bool waitForPc, CancellationToken cancellationToken = default)
    {
        ThrowIfBusy();
        // A change of the services ends with its check or its undo, which the restart would cut.
        if (_deployments.Busy is { } running) throw new JsonRpcException(PackagesErrorCodes.Busy, running);

        // Nothing writes the other copy while its trial is ordered, nor after: the machine restarts.
        _busy = "The machine restarts to try the other copy of the system.";
        bool isOrdered = false;
        try
        {
            await _machine.StartOtherOnceAsync(waitForPc);
            isOrdered = true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or LinuxException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The other copy of the system cannot be tried: {exception.Message}");
        }
        finally
        {
            if (!isOrdered) _busy = null;
        }
        _hasOrderedTrial = true;
        Log.Info($"The machine restarts to try the other copy of the system{(waitForPc ? ", which waits for the PC" : string.Empty)}.");
        _machine.Reboot();
    }

    /// <inheritdoc />
    public Task ConfirmAsync(CancellationToken cancellationToken = default)
    {
        if (_trialConfirmed.TrySetResult()) Log.Info("The PC reaches this copy of the system on trial.");
        return Task.CompletedTask;
    }

    private void ThrowIfBusy()
    {
        if (_busy is { } busy) throw new JsonRpcException(PackagesErrorCodes.Busy, $"{busy} Wait until it has ended, and try again.");
    }

    /// <summary>Computes the plan of a set. The files are read on another thread.</summary>
    private async Task<PackagePlan> CreateAsync(PackageSet set, string? assumeAccepted)
    {
        bool isStrict = _isStrict();
        return await Task.Run(() => PackagePlan.Create(_image, set, _machine.ReadFiles, isStrict, assumeAccepted), CancellationToken.None);
    }
}
