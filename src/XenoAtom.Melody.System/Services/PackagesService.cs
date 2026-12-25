// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The side of System for <c>melody.update</c>: runs the installed packages, and writes the other copy of the system or the one of another disk. It believes nothing that it can check itself, because a package could have taken
/// <c>melody.update</c> over: it computes the plan and the rights of each set, and checks the signature of an image again. On the loop.
/// </summary>
internal sealed class PackagesService : IPackages
{
    private static readonly Logger Log = LogManager.GetLogger("packages");

    private const int MaxPathLength = 128;

    private readonly DeploymentManager _deployments;
    private readonly ChangeGate _gate;
    private readonly DeploymentPlan _image;
    private readonly IPackagesMachine _machine;
    private readonly string? _refusal;
    private readonly bool _isStrict;
    private readonly string? _testStop;
    private readonly Func<string, Task<bool>> _deleteSettings;
    private readonly TaskCompletionSource _trialConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _hasOrderedTrial;

    /// <summary>Creates the service.</summary>
    /// <param name="deployments">Applies a set.</param>
    /// <param name="gate">Lets one change run at a time.</param>
    /// <param name="image">The plan and the policy of the image, without packages.</param>
    /// <param name="machine">The disk and the firmware.</param>
    /// <param name="refusal">Why no package runs in this mode, or <see langword="null"/> in the normal system.</param>
    /// <param name="isStrict">Whether the paired PC is refused, as in a release image: the boot option <c>melody.strict=1</c>.</param>
    /// <param name="testStop">See <see cref="PackagesInfo.TestStop"/>.</param>
    /// <param name="deleteSettings">Deletes what this machine sets for a service that is gone. See <see cref="SettingsManager.DeleteAsync"/>.</param>
    internal PackagesService(DeploymentManager deployments, ChangeGate gate, DeploymentPlan image, IPackagesMachine machine, string? refusal, bool isStrict, string? testStop, Func<string, Task<bool>> deleteSettings)
    {
        _deployments = deployments;
        _gate = gate;
        _image = image;
        _machine = machine;
        _refusal = refusal ?? (machine.IsStored ? null : "The machine runs without its disk, so the packages are not there. Repair or prepare the disk in the rescue mode.");
        _isStrict = isStrict;

        // Nobody stops a change of a release image.
        _testStop = image.Plan.IsDevelopment ? testStop : null;
        _deleteSettings = deleteSettings;
        if (machine.WaitingTrial is null) _trialConfirmed.SetResult();
    }

    /// <summary>
    /// Gets a task that ends when PID 1 may learn that this copy of the system works: at once, or, for a copy on trial that waits for the PC, after <see cref="ConfirmAsync"/>. Without it, PID 1 goes
    /// back to the other copy by itself. From any thread.
    /// </summary>
    internal Task CanBeReady => _trialConfirmed.Task;

    /// <summary>Gets or sets what tells whether PID 1 knows that this generation and copy of the system work.</summary>
    internal Func<bool> IsConfirmed { get; init; } = static () => true;

    /// <summary>Gets or sets what gives the settings of this machine for another disk. See <see cref="SettingsManager.ExportAsync"/>. No setting changes meanwhile, because the caller has the gate.</summary>
    internal Func<Task<TransferredSettings?>> ExportSettings { get; init; } = static () => Task.FromResult<TransferredSettings?>(null);

    /// <summary>
    /// Tells why nobody may change now what other versions of the system or of a service read too, such as the settings: the version that runs is only tried, and the one from before can come back. Whoever asks has the
    /// gate, so nothing else begins a trial.
    /// </summary>
    /// <returns>The reason and what to do, or <see langword="null"/>.</returns>
    internal async Task<string?> FindTrialAsync()
    {
        if (_machine.IsOnTrial && !IsConfirmed())
            return "This version of System is only tried, and the one from before can come back. Wait until it is confirmed, which takes a minute at most, and try again.";
        if (_refusal is not null) return null;
        try
        {
            int current = await Task.Run(_machine.ReadCurrentSet);
            int running = _deployments.Packages.Set.Number;
            return current == running ? null : $"The set {running} of installed packages is only tried, and the set {current} can come back. Wait until {PackageLayout.UpdateService} has ended its change, and try again.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
        {
            return $"It is not known whether the installed packages that run are only tried: {exception.Message}";
        }
    }

    /// <inheritdoc />
    public Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new PackagesInfo(_image.Policy.Trust, _image.Plan.IsDevelopment, _refusal is null, _machine.IsStored, _deployments.Packages.LeftOut) { IsStrict = _isStrict, TestStop = _testStop });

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
        using ChangeGate.Pass pass = Enter($"The data of the removed package {package} is deleted.");

        // The data of a service that is there belongs to it, also when the user is another one: also of one that the PC has deployed.
        if (BootPlanBuilder.IsReserved(package)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{package} belongs to System, so its data stays.");
        if (_image.Plan.Find(package) is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{package} is a service of the image, so its data stays.");
        if (_deployments.Current.Plan.Find(package) is not null || Array.Exists(_deployments.Packages.Set.Packages, other => other.Id == package))
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{package} is there, so its data stays. Remove the package first.");
        try
        {
            // A package without a directory for its data can have settings.
            bool hadSettings = await _deleteSettings(package);
            if (await Task.Run(() => _machine.DeleteState(package, user), CancellationToken.None) || hadSettings) Log.Info($"The data of the removed package {package} is deleted.");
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
        ChangeGate.Pass pass;
        try
        {
            if (imageJson is null || os is null || kernel is null || initramfs is null) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "An image needs its image.json and its three files.");
            image = Check(imageJson, signature);
            pass = Enter($"The copy of the system is written with the image {image.Version} ({image.Generation}).");
        }
        catch
        {
            os?.Dispose();
            kernel?.Dispose();
            initramfs?.Dispose();
            throw;
        }

        var texts = new CopyTexts(
            Begin: $"The other copy of the system is written with the image {image.Version} ({image.Generation}).",
            DoesNotFit: "The image does not fit this machine",
            Failed: "The other copy of the system was not written completely, so it cannot start");
        await foreach (CopyProgress value in CopyAsync(pass, texts, JsonRpcErrorCodes.InvalidParams, async (onStep, stop) =>
        {
            await _machine.WriteOtherAsync(image, os, kernel, initramfs, onStep, stop);
            return null;
        }, cancellationToken)) yield return value;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<CopyProgress> InstallToDiskAsync(string disk, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (disk is not { Length: > 0 and <= MaxPathLength } || disk.Any(char.IsControl)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'disk' has to be the path of a disk, such as /dev/nvme0n1.");
        ChangeGate.Pass pass = Enter($"The system is installed on {disk}.");
        var texts = new CopyTexts(
            Begin: $"The system that runs is installed on {disk}.",
            DoesNotFit: $"The system cannot be installed on {disk}",
            Failed: $"The system was not installed completely on {disk}, so the disk does not start");
        await foreach (CopyProgress value in CopyAsync(pass, texts, JsonRpcErrorCodes.WrongState, async (onStep, stop) =>
        {
            TransferredSettings? settings = await ExportSettings();
            try
            {
                return await _machine.InstallToDiskAsync(disk, settings, onStep, stop);
            }
            finally
            {
                settings?.Clear();
            }
        }, cancellationToken)) yield return value;
    }

    /// <summary>Writes a copy of the system, as the only one that does, and gives its progress. An exception of the machine becomes an error that says whether something has changed.</summary>
    /// <param name="pass">The right to write it, which ends with this call.</param>
    /// <param name="texts">What people read.</param>
    /// <param name="doesNotFit">The code of the error when the system does not fit, and nothing has changed.</param>
    /// <param name="copy">Writes the copy. Its result is a warning, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the stream, and stops to write.</param>
    private async IAsyncEnumerable<CopyProgress> CopyAsync(ChangeGate.Pass pass, CopyTexts texts, int doesNotFit, Func<Func<SystemCopyStep, Task>, CancellationToken, Task<string?>> copy, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Channel<CopyProgress> progress = Channel.CreateUnbounded<CopyProgress>(new UnboundedChannelOptions { SingleReader = true });
        progress.Writer.TryWrite(new CopyProgress(UpdateSteps.Checking, 0));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<string?> written = WriteAsync();
        try
        {
            await foreach (CopyProgress value in progress.Reader.ReadAllAsync(cancellationToken)) yield return value;
        }
        finally
        {
            // A caller that stops reading stops the copy, and the call ends with it: nothing writes after it, and the next call is not refused as busy.
            stop.Cancel();
            await ((Task)written).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
        yield return new CopyProgress(UpdateSteps.Done, 100) { Warning = await written };

        async Task<string?> WriteAsync()
        {
            Log.Info(texts.Begin);
            bool hasChanged = false;
            try
            {
                return await copy(step =>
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
                throw new JsonRpcException(doesNotFit, $"{texts.DoesNotFit}: {exception.Message}");
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or LinuxException or ArgumentException)
            {
                Log.Error(exception, $"{texts.Failed}.");
                throw new JsonRpcException(PackagesErrorCodes.CopyFailed, $"{texts.Failed}: {exception.Message} Try again.");
            }
            finally
            {
                pass.Dispose();
                progress.Writer.TryComplete();
            }
        }
    }

    /// <summary>What people read about a copy of the system.</summary>
    /// <param name="Begin">The line in the log at its beginning.</param>
    /// <param name="DoesNotFit">The begin of the error when nothing has changed.</param>
    /// <param name="Failed">The begin of the error when it was not written completely.</param>
    private sealed record CopyTexts(string Begin, string DoesNotFit, string Failed);

    /// <summary>Checks the signature before anything else of the image is read, because melody.update could have been taken over. Then it reads the description.</summary>
    private SystemImageInfo Check(string imageJson, string? signature)
    {
        byte[] json = Encoding.UTF8.GetBytes(imageJson);
        if (!ImageSignature.Verify(json, signature, _image.Policy.Trust.ImageKeys, out string? problem) && (signature is not null || !_image.Plan.IsDevelopment || _isStrict))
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
        // Nothing changes while the trial is ordered, nor after: the machine restarts. A change that runs ends first, because the restart would cut its check or its undo.
        ChangeGate.Pass pass = Enter("The machine restarts to try the other copy of the system.");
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
            if (!isOrdered) pass.Dispose();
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

    private ChangeGate.Pass Enter(string text) => _gate.Enter($"{text} Wait until it has ended, and try again.", PackagesErrorCodes.Busy);

    /// <summary>Computes the plan of a set. The files are read on another thread.</summary>
    private async Task<PackagePlan> CreateAsync(PackageSet set, string? assumeAccepted)
    {
        return await Task.Run(() => PackagePlan.Create(_image, set, _machine.ReadFiles, _isStrict, assumeAccepted), CancellationToken.None);
    }
}
