// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.UpdateService;

/// <summary>
/// Installs, updates and removes packages, writes a new image into the other copy of the system, and has System install the running one on another disk. It checks what comes from the PC before System sees anything of it, and runs without root. A
/// package that takes its reader over could install packages in the name of an owner that the image trusts, but System still limits their rights to the level of that owner, and checks the
/// signature of an image itself.
/// </summary>
/// <remarks>
/// One operation runs at a time. Copying, hashing and extracting run on other threads, so that the loop answers System in the meantime. The installed packages are files in the state directory, laid
/// out as <see cref="PackageLayout"/> says, and System reads them at each start of the machine.
/// </remarks>
[MelodyService(PackageLayout.UpdateService, Start = ServiceStart.Boot)]
[UseStateDirectory]
[UseSetting(StrictSetting, "1 refuses packages and images from the paired PC, as a release image does. Tests use it to try what a release refuses.", Default = "0")]
[UseSetting(TestStopSetting, "For a test that cuts the power in the middle of a change: extracted, stored, applied or named stops each change after this step until the service ends. Empty: no stop.", Default = "")]
[ServiceLimits(MemoryMiB = 256)]
internal sealed class UpdateService(ServiceContext context, IPackages packages, IDevlink? devlink) : IUpdate, IServiceStart
{
    /// <summary>The setting that refuses the PC as a source.</summary>
    internal const string StrictSetting = PackageLayout.StrictSetting;

    /// <summary>The setting that stops a change halfway, for a test that cuts the power there.</summary>
    internal const string TestStopSetting = "test-stop";

    /// <summary>How many ended operations are kept for <see cref="WatchAsync"/>.</summary>
    internal const int KeptOperations = 16;

    /// <summary>The most bytes that the extracted package and the rest of the disk may leave free.</summary>
    internal const long SpareSpace = 64L << 20;

    private const int MaxAccepted = 100, MaxAcceptedLength = 256, MaxImageJsonLength = 16 * 1024, MaxPathLength = 128;
    private const string AspNetCorePath = "/usr/dotnet/shared/Microsoft.AspNetCore.App";

    private readonly Dictionary<int, Watched<UpdateState>> _operations = [];
    private readonly Queue<int> _ended = new();

    // A restart of the service must not give the numbers of the operations before it again: a tool could watch the wrong one.
    private int _nextOperation = RandomNumberGenerator.GetInt32(1, 1 << 30);
    private readonly TaskCompletionSource _restored = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _busy;
    private PackageStore? _store;

    // Whether System runs the current set, as far as this service knows. After a change that System has not answered, it may run another one, whose folders must stay.
    private bool _runsCurrent;

    /// <summary>Gets how a descriptor from <c>melody.devlink</c> is read. A test on Windows replaces it.</summary>
    internal Func<OwnedFd, Stream> OpenDescriptor { get; init; } = static descriptor => new FileStream(new SafeFileHandle((nint)descriptor.Detach(), ownsHandle: true), FileAccess.Read);

    /// <summary>Gets whether the image has ASP.NET Core, which a package can use. A test replaces it.</summary>
    internal bool HasAspNetCore { get; init; } = Directory.Exists(AspNetCorePath);

    /// <summary>Gets the free bytes of the disk of a folder. A test replaces it.</summary>
    internal Func<string, long> FreeSpace { get; init; } = GetFreeSpace;

    /// <summary>Gets how long the service waits before it asks System again. A test shortens it.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets how long the service asks System again to apply a set: System can still be busy with a change that began before a crash of this service.</summary>
    internal TimeSpan MaxApplyWait { get; init; } = TimeSpan.FromSeconds(60);

    private PackageStore Store => _store ??= new PackageStore(context.StateDirectory);

    private bool IsStrict => context.GetSetting(StrictSetting) == "1";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        context.RunInBackground(RestoreAsync);
        return Task.CompletedTask;
    }

    public async Task<InstalledPackage[]> ListPackagesAsync(CancellationToken cancellationToken)
    {
        await _restored.Task.WaitAsync(cancellationToken);
        PackagesInfo info = await GetStoredInfoAsync(cancellationToken);
        PackageSet set = await Task.Run(() => Store.ReadSet(Store.ReadCurrentNumber()), cancellationToken);
        return [.. set.Packages.Select(package => new InstalledPackage(package.Id, package.Version, package.Source, package.Accepted,
            !info.RunsPackages ? "The machine runs in the rescue mode, which runs no packages." : Array.Find(info.LeftOut, left => left.Id == package.Id)?.Reason))];
    }

    public async Task<PackageCheck> CheckPackageAsync(string sha256, CancellationToken cancellationToken)
    {
        CheckHash(sha256);
        await _restored.Task.WaitAsync(cancellationToken);
        Enter($"checks the package {sha256}");
        try
        {
            Candidate candidate = await PrepareAsync(sha256, [], operation: null, cancellationToken);
            return new PackageCheck(candidate.Package.Id, candidate.Package.Version, candidate.InstalledVersion, candidate.Package.Source, candidate.Check.Rights, [.. candidate.Errors]);
        }
        finally
        {
            _busy = null;
        }
    }

    public async Task<int> InstallPackageAsync(string sha256, string[] accepted, CancellationToken cancellationToken)
    {
        CheckHash(sha256);
        ArgumentNullException.ThrowIfNull(accepted);
        if (accepted.Length > MaxAccepted || accepted.Any(static name => name is null || name.Length > MaxAcceptedLength || name.Any(char.IsControl)))
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'accepted' has at most {MaxAccepted} names of rights, such as 'listen:7000', each with at most {MaxAcceptedLength} characters.");
        await _restored.Task.WaitAsync(cancellationToken);
        return await StartAsync($"prepares the installation of {sha256}", () => Task.FromResult(new OperationStart($"install the package {sha256}", (operation, stopping) => InstallAsync(operation, sha256, accepted, stopping))));
    }

    public async Task<int> RemovePackageAsync(string package, bool deleteState, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);
        if (!ServiceName.IsValid(package)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{PackageText.Show(package)}' is not the id of a package.");
        await _restored.Task.WaitAsync(cancellationToken);
        return await StartAsync($"prepares the removal of {package}", async () =>
        {
            await GetStoredInfoAsync(cancellationToken);
            (PackageSet current, PackageNumbers numbers) = await Task.Run(() => (Store.ReadSet(Store.ReadCurrentNumber()), Store.ReadNumbers()), cancellationToken);
            PackageEntry? entry = current.Find(package);
            if (entry is null && !(deleteState && numbers.Users.ContainsKey(package)))
                throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The package {package} is not installed. ListPackagesAsync tells which ones are.");
            string title = entry is null ? $"delete the data of {package}" : $"remove {package} {entry.Version}{(deleteState ? " and its data" : string.Empty)}";
            return new OperationStart(title, (operation, stopping) => RemoveAsync(operation, package, deleteState, stopping));
        });
    }

    public async Task<int> UndoAsync(CancellationToken cancellationToken)
    {
        await _restored.Task.WaitAsync(cancellationToken);
        return await StartAsync("prepares an undo", async () =>
        {
            await GetStoredInfoAsync(cancellationToken);
            PackageSet current = await Task.Run(() => Store.ReadSet(Store.ReadCurrentNumber()), cancellationToken);
            if (current.Number == 0) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "No package was installed or removed, so there is nothing to take back.");
            PackageSet previous;
            try
            {
                previous = await Task.Run(() => Store.ReadSet(current.Previous), cancellationToken);
            }
            catch (FileNotFoundException)
            {
                throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine keeps only the last {PackageStore.KeptSets} sets of packages, and the one before '{current.Reason}' is not among them.");
            }
            return new OperationStart($"undo '{current.Reason}'", async (operation, stopping) =>
            {
                await ChangeAsync(operation, previous, isNew: false, stopping);
                Finish(operation);
            });
        });
    }

    public Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken) => AskSystemAsync(() => packages.GetCopiesAsync(cancellationToken));

    public async Task<int> InstallImageAsync(ImageFiles image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.ImageJson is not { Length: > 0 and <= MaxImageJsonLength }) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'imageJson' has to be the content of image.json, with at most {MaxImageJsonLength} characters.");
        await _restored.Task.WaitAsync(cancellationToken);
        return await StartAsync("prepares the installation of an image", async () =>
        {
            // The signature first: nothing of the image is read before.
            byte[] json = Encoding.UTF8.GetBytes(image.ImageJson);
            PackagesInfo info = await AskSystemAsync(() => packages.GetInfoAsync(cancellationToken));
            if (!ImageSignature.Verify(json, image.Signature, info.Trust.ImageKeys, out string? problem) && (image.Signature is not null || !info.IsDevelopment || IsStrict))
                throw new JsonRpcException(UpdateErrorCodes.Refused, $"This machine does not accept the image: {problem}");
            SystemImageInfo parsed;
            try
            {
                parsed = SystemImageInfo.Parse(json);
            }
            catch (InvalidDataException exception)
            {
                throw new JsonRpcException(UpdateErrorCodes.Refused, $"The image cannot be installed: {PackageText.Show(exception.Message, 1000)}");
            }
            IDevlink link = devlink ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "This image has no door for the PC (melody.devlink), so the machine has no files from it.");
            return new OperationStart($"install the image {PackageText.Show(parsed.Version)} ({parsed.Generation})", (operation, stopping) => WriteImageAsync(operation, image, parsed, link, stopping));
        });
    }

    public async Task<int> InstallToDiskAsync(string disk, CancellationToken cancellationToken)
    {
        if (disk is not { Length: > 0 and <= MaxPathLength }) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'disk' has to be the path of a disk, such as /dev/nvme0n1. IStorage.ListDisksAsync gives it.");
        await _restored.Task.WaitAsync(cancellationToken);
        return await StartAsync("prepares the installation on a disk", () => Task.FromResult(new OperationStart($"install the system on {PackageText.Show(disk)}", (operation, stopping) => InstallToDiskAsync(operation, disk, stopping))));
    }

    public async Task RollBackImageAsync(CancellationToken cancellationToken)
    {
        await _restored.Task.WaitAsync(cancellationToken);
        Enter("restarts with the other copy of the system");
        try
        {
            await AskSystemAsync(async () =>
            {
                await packages.TryOtherCopyAsync(waitForPc: true, cancellationToken);
                return true;
            });
        }
        finally
        {
            _busy = null;
        }
    }

    public Task ConfirmAsync(CancellationToken cancellationToken) => AskSystemAsync(async () =>
    {
        await packages.ConfirmAsync(cancellationToken);
        return true;
    });

    public async IAsyncEnumerable<UpdateState> WatchAsync(int operation, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!_operations.TryGetValue(operation, out Watched<UpdateState>? state))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The service does not know the operation {operation}, for example because it has started again since. ListPackagesAsync and GetSystemAsync tell what runs.");
        await foreach (UpdateState value in state.WatchAsync(cancellationToken))
        {
            yield return value;
            if (value.Result != DeploymentResult.Running) yield break;
        }
    }

    /// <summary>Applies the stored set again, so that a crash of this service in the middle of a change leaves nothing that is not stored. Then it deletes what no set needs.</summary>
    private async Task RestoreAsync(CancellationToken stopping)
    {
        try
        {
            PackagesInfo info = await packages.GetInfoAsync(stopping);
            if (!info.IsStored) return;

            // Without packages, System uses none of their folders.
            _runsCurrent = !info.RunsPackages;
            if (info.RunsPackages)
            {
                try
                {
                    int current = await Task.Run(Store.ReadCurrentNumber, stopping);
                    PackageSet set = await Task.Run(() => Store.ReadSet(current), stopping);
                    DeploymentState last = await ApplyAsync(set, null, stopping);
                    _runsCurrent = last.Result == DeploymentResult.Done;
                    if (!_runsCurrent) context.Log.Error($"The installed packages of the set {current} do not run: {last.Error}");
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    context.Log.Error($"The installed packages cannot be started again: {exception.Message}");
                }
            }
            await CleanAsync(keepIncoming: null, stopping);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            context.Log.Error($"The installed packages cannot be restored: {exception.Message}");
        }
        finally
        {
            _restored.TrySetResult();
        }
    }

    /// <summary>Lets System write the other copy of the system from the files of the PC, and restart with it on trial.</summary>
    private async Task WriteImageAsync(Watched<UpdateState> operation, ImageFiles files, SystemImageInfo image, IDevlink link, CancellationToken stopping)
    {
        // System checks the signature again, copies the files and compares their hashes with image.json, so they go to it as they are.
        using OwnedFd os = await link.OpenFileAsync(image.Os.Sha256, stopping);
        using OwnedFd kernel = await link.OpenFileAsync(image.Kernel.Sha256, stopping);
        using OwnedFd initramfs = await link.OpenFileAsync(image.Initramfs.Sha256, stopping);
        await foreach (CopyProgress progress in packages.WriteOtherCopyAsync(files.ImageJson, files.Signature, os, kernel, initramfs, stopping)) Show(operation, progress);

        // The machine restarts now. The new copy stays when the PC confirms that it reaches it.
        await packages.TryOtherCopyAsync(waitForPc: true, stopping);
        operation.Value = operation.Value with { Result = DeploymentResult.Done, Step = UpdateSteps.Restarting, Percent = 100, NeedsConfirmation = true };
    }

    /// <summary>Lets System write the copy that runs on another disk. System checks the disk itself.</summary>
    private async Task InstallToDiskAsync(Watched<UpdateState> operation, string disk, CancellationToken stopping)
    {
        await foreach (CopyProgress progress in packages.InstallToDiskAsync(disk, stopping)) Show(operation, progress);
        Finish(operation);
    }

    private static void Show(Watched<UpdateState> operation, CopyProgress progress)
    {
        // The operation itself says when it is done.
        operation.Value = progress.Step == UpdateSteps.Done
            ? operation.Value with { Warning = progress.Warning }
            : operation.Value with { Step = progress.Step, Percent = progress.Percent };
    }

    private async Task InstallAsync(Watched<UpdateState> operation, string sha256, string[] accepted, CancellationToken stopping)
    {
        Candidate candidate = await PrepareAsync(sha256, accepted, operation, stopping);
        operation.Value = operation.Value with { Title = $"install {candidate.Package.Id} {candidate.Package.Version}" };
        RequestedRight[] missing = [.. candidate.Check.Rights.Where(static right => right.NeedsAcceptance)];
        if (missing.Length > 0)
        {
            string names = string.Join(", ", missing.Select(static right => $"{right.Name} ({right.Level}: {right.Description})"));
            throw new UpdateException($"{candidate.Package.Id} {candidate.Package.Version} asks for rights that nobody has accepted: {names}. Install it again, and accept them by their names: " +
                string.Join(' ', missing.Select(static right => $"--accept {right.Name}")) + ".");
        }
        if (candidate.Errors.Count > 0) throw new UpdateException(string.Join(' ', candidate.Errors));
        await StopForTestAsync("extracted", stopping);
        await ChangeAsync(operation, candidate.Set, isNew: true, stopping);
        Finish(operation);
    }

    private async Task RemoveAsync(Watched<UpdateState> operation, string package, bool deleteState, CancellationToken stopping)
    {
        (PackageSet current, PackageNumbers numbers) = await Task.Run(() => (Store.ReadSet(Store.ReadCurrentNumber()), Store.ReadNumbers()), stopping);
        if (current.Find(package) is { } entry)
        {
            // Such a package has the user of the service of the image, whose data it is. Nothing changes when the data cannot be deleted.
            if (deleteState && (await packages.CheckAsync(current, package, stopping)).ImageVersion is { } imageVersion)
                throw new UpdateException($"The data of {package} belongs to {package} {imageVersion} of the image, which runs again after the removal. Remove the package without deleting its data.");
            PackageSet set = current with { Packages = [.. current.Packages.Where(other => other.Id != package)] };
            PackageSetCheck check = await packages.CheckAsync(set, null, stopping);
            if (check.Errors.Length > 0) throw new UpdateException($"{package} cannot be removed: {string.Join(' ', check.Errors)}");
            await ChangeAsync(operation, set with { Reason = $"remove {package} {entry.Version}" }, isNew: true, stopping);
        }
        if (deleteState) await packages.DeleteStateAsync(package, numbers.Users[package], stopping);
        Finish(operation);
    }

    private static void Finish(Watched<UpdateState> operation) =>
        operation.Value = operation.Value with { Result = DeploymentResult.Done, Step = UpdateSteps.Done, Percent = 100, NeedsConfirmation = false };

    /// <summary>
    /// Makes a set the one that runs: it is stored, applied by System, and then named in <see cref="PackageLayout.CurrentFile"/>. A power cut before this last step leaves the old set, after it the new
    /// one. In the rescue mode, which runs no packages, the set is only stored for the next normal start.
    /// </summary>
    /// <param name="operation">The operation.</param>
    /// <param name="target">The set.</param>
    /// <param name="isNew">Whether the set is new, and gets its number here. The set of <see cref="UndoAsync"/> is an earlier one, and keeps its number.</param>
    /// <param name="stopping">Stops the service.</param>
    private async Task ChangeAsync(Watched<UpdateState> operation, PackageSet target, bool isNew, CancellationToken stopping)
    {
        PackagesInfo info = await GetStoredInfoAsync(stopping);
        PackageSet old = await Task.Run(() => Store.ReadSet(Store.ReadCurrentNumber()), stopping);
        PackageSet set = isNew ? await Task.Run(() => StoreNew(target), stopping) : target;
        await StopForTestAsync("stored", stopping);
        if (info.RunsPackages)
        {
            operation.Value = operation.Value with { Step = UpdateSteps.Applying, Percent = 0 };
            DeploymentState last;
            try
            {
                last = await ApplyAsync(set, operation, stopping);
            }
            catch (UnansweredException exception)
            {
                // System may run the new set, the old one, or still change: the stored one is asked for again.
                _runsCurrent = false;
                bool back = await PutBackAsync(old, stopping);
                throw new UpdateException($"{exception.Message} {(back ? "The old set runs again." : "Which set runs is not known: the machine runs the stored one, which ListPackagesAsync shows, after its next start.")}");
            }
            if (last.Result != DeploymentResult.Done)
            {
                // System has put back what ran before.
                string error = last.Error ?? "A service of the new set does not work.";
                throw new UpdateException(last.CrashReport is { } report ? $"{error} The report of the crash is {report}." : error);
            }
        }

        await StopForTestAsync("applied", stopping);
        if (await WriteCurrentAsync(set.Number, stopping) is { } problem)
        {
            if (info.RunsPackages) await PutBackAsync(old, stopping);
            throw new UpdateException($"The new set works, but the disk does not keep it ({problem}), so the old one is back. Free some space on the disk, and try again.");
        }
        _runsCurrent = true;
        await StopForTestAsync("named", stopping);
        await CleanAsync(keepIncoming: null, stopping);
    }

    /// <summary>Stops a change for good after the step that the setting <see cref="TestStopSetting"/> names, so that a test cuts the power exactly there. The loop goes on answering.</summary>
    private async Task StopForTestAsync(string step, CancellationToken stopping)
    {
        if (context.GetSetting(TestStopSetting) != step) return;
        context.Log.Warn($"The change stops after the step '{step}', as the setting {TestStopSetting} says, until the service ends.");
        await Task.Delay(Timeout.Infinite, stopping);
    }

    /// <summary>Names the set that runs. The rename is the commit: when only the flush after it fails, the set is named, and a power cut can still bring back the old one, which System then runs too.</summary>
    /// <returns>Why the set is not named, or <see langword="null"/> when it is.</returns>
    private async Task<string?> WriteCurrentAsync(int number, CancellationToken stopping)
    {
        try
        {
            await Task.Run(() => Store.WriteCurrent(number), stopping);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            context.Log.Error($"The set {number} cannot be named as the one that runs: {exception.Message}");
            try
            {
                return await Task.Run(Store.ReadCurrentNumber, CancellationToken.None) == number ? null : exception.Message;
            }
            catch (Exception readError) when (readError is not OperationCanceledException)
            {
                return exception.Message;
            }
        }
    }

    /// <summary>Lets System apply the stored set again after a change that has failed halfway. An error goes to the log: the error of the change matters more.</summary>
    /// <returns>Whether the stored set runs.</returns>
    private async Task<bool> PutBackAsync(PackageSet old, CancellationToken stopping)
    {
        try
        {
            DeploymentState last = await ApplyAsync(old, null, stopping);
            _runsCurrent = last.Result == DeploymentResult.Done;
            if (!_runsCurrent) context.Log.Error($"The set {old.Number} does not run again: {last.Error}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            _runsCurrent = false;
            context.Log.Error($"The set {old.Number} cannot be applied again: {exception.Message}. The service applies the stored set when it starts again.");
        }
        return _runsCurrent;
    }

    /// <summary>Deletes what no set needs, as far as it is safe now. An error goes to the log: nothing depends on it, and the next change or start tries again.</summary>
    private async Task CleanAsync(string? keepIncoming, CancellationToken cancellationToken)
    {
        bool all = _runsCurrent;
        try
        {
            await Task.Run(() =>
            {
                if (all) Store.Clean(Store.ReadCurrentNumber(), keepIncoming);
                else Store.CleanTemporary(keepIncoming);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            context.Log.Warn($"The files that no set needs cannot all be deleted: {exception.Message}");
        }
    }

    /// <summary>Gives a set the next number, and stores it. A number is never given twice, also not after an undo.</summary>
    private PackageSet StoreNew(PackageSet target)
    {
        PackageNumbers numbers = Store.ReadNumbers();
        int current = Store.ReadCurrentNumber();
        int number = Math.Max(numbers.LastSet, current) + 1;
        PackageSet set = target with { Number = number, Previous = current, Time = context.Time.GetUtcNow() };
        foreach (PackageEntry package in set.Packages) numbers = numbers.GetUser(package.Id).Numbers;
        Store.WriteNumbers(numbers with { LastSet = number });
        Store.WriteSet(set);
        return set;
    }

    /// <summary>
    /// Lets System apply a set. When the connection breaks, or System is still busy with an earlier change, it asks again with the same set, for at most <see cref="MaxApplyWait"/>: System goes on
    /// without its caller, and only its answer says which set runs.
    /// </summary>
    /// <exception cref="UnansweredException">System has not answered in time.</exception>
    private async Task<DeploymentState> ApplyAsync(PackageSet set, Watched<UpdateState>? operation, CancellationToken stopping)
    {
        long start = context.Time.GetTimestamp();
        while (true)
        {
            DeploymentState? last = null;
            try
            {
                await foreach (DeploymentState state in packages.ApplyAsync(set, stopping))
                {
                    last = state;
                    if (operation is not null) operation.Value = operation.Value with { NeedsConfirmation = state.NeedsConfirmation };
                }
                return last ?? throw new UpdateException("System has not said how the change of the services has ended.");
            }
            catch (JsonRpcException exception) when (exception.Code == PackagesErrorCodes.Refused)
            {
                throw new UpdateException(exception.Message);
            }
            catch (Exception exception) when (IsUnanswered(exception))
            {
                if (context.Time.GetElapsedTime(start) >= MaxApplyWait)
                    throw new UnansweredException($"System has not applied the set {set.Number} within {MaxApplyWait.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s: {exception.Message}");
                context.Log.Warn($"System has not answered while it applied the set {set.Number}, so it is asked again: {exception.Message}");
                await Task.Delay(RetryDelay, context.Time, stopping);
            }
        }
    }

    /// <summary>Finds out whether a failure leaves System changing without its caller: a broken connection, or System still busy with an earlier change.</summary>
    private static bool IsUnanswered(Exception exception) => exception switch
    {
        OperationCanceledException or UpdateException => false,
        JsonRpcException rpc => rpc.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded or PackagesErrorCodes.Busy,
        _ => true,
    };

    /// <summary>Copies a package, checks it, extracts it, and lets System check the set with it.</summary>
    private async Task<Candidate> PrepareAsync(string sha256, string[] accepted, Watched<UpdateState>? operation, CancellationToken cancellationToken)
    {
        PackagesInfo info = await GetStoredInfoAsync(cancellationToken);
        if (!info.RunsPackages) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine runs in the rescue mode, which runs no packages. Start it normally to install one.");
        string path = await GetFileAsync(sha256, cancellationToken);
        string[] certificates = [.. NuGetSignature.Certificates, .. info.Trust.Certificates];
        bool strict = IsStrict;

        (PackageSet current, PackageNumbers numbers) = await Task.Run(() => (Store.ReadSet(Store.ReadCurrentNumber()), Store.ReadNumbers()), cancellationToken);
        PackageContent content;
        using (SafeFileHandle file = File.OpenHandle(path))
        {
            PackageArchive archive;
            try
            {
                (archive, content) = await Task.Run(() =>
                {
                    PackageArchive opened = PackageArchive.Open(file);
                    return (opened, PackageReader.Read(opened, certificates, HasAspNetCore));
                }, cancellationToken);
            }
            catch (InvalidDataException exception)
            {
                throw new JsonRpcException(UpdateErrorCodes.Refused, $"The file {sha256} is not a package that this machine can install: {exception.Message}");
            }

            string? source = FindSource(content, info, out string? problem);
            if (source is null && !(info.IsDevelopment && !strict))
                throw new JsonRpcException(UpdateErrorCodes.Refused, $"This machine does not accept {content.Manifest.Id} {content.Manifest.Version}: {problem}. {DescribeTrust(info, strict)}");

            PackageEntry? installed = current.Find(content.Manifest.Id);
            var entry = new PackageEntry(content.Manifest.Id, content.Manifest.Version, sha256, numbers.GetUser(content.Manifest.Id).User, source ?? PackageSource.Pc, []);
            string folder = Store.GetFolder(entry);
            if (!Directory.Exists(folder))
            {
                // The folders of packages that were only checked go first, so that the disk keeps one at most.
                await CleanAsync(keepIncoming: sha256, cancellationToken);
                if (operation is not null) operation.Value = operation.Value with { Step = UpdateSteps.Extracting, Percent = 0 };
                await Task.Run(() => Extract(archive, content, entry, operation, cancellationToken), cancellationToken);
            }

            Candidate candidate = await CheckCandidateAsync(current, installed, entry, accepted, cancellationToken);
            if (source is not null && candidate.Errors.Any(static error => error.StartsWith(PlanError.NotTrusted, StringComparison.Ordinal)) && info.IsDevelopment && !strict)
            {
                // The owner is trusted with less than the package asks for. A development image trusts the PC with all of it.
                candidate = await CheckCandidateAsync(current, installed, entry with { Source = PackageSource.Pc }, accepted, cancellationToken);
            }
            return candidate;
        }
    }

    private async Task<Candidate> CheckCandidateAsync(PackageSet current, PackageEntry? installed, PackageEntry entry, string[] accepted, CancellationToken cancellationToken)
    {
        // What a person has accepted for the installed version counts for a new one from the same source, as far as it asks for it.
        string[] all = [.. accepted.Concat(installed is not null && installed.Source == entry.Source ? installed.Accepted : []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        // The set that would come after the current one. StoreNew gives it its number once it is installed.
        PackageSet set = current with
        {
            Number = current.Number + 1,
            Previous = current.Number,
            Reason = installed is null ? $"install {entry.Id} {entry.Version}" : $"update {entry.Id} {installed.Version} to {entry.Version}",
            Packages = [.. current.Packages.Where(package => package.Id != entry.Id).Append(entry with { Accepted = all }).OrderBy(static package => package.Id, StringComparer.Ordinal)],
        };
        PackageSetCheck check = await AskSystemAsync(() => packages.CheckAsync(set, entry.Id, cancellationToken));
        PackageRight[] rights = [.. check.Rights.Where(static right => right.Level != PermissionLevel.Normal).Select(static right => new PackageRight(right.Name, right.Level, right.Description))];
        // The names of the rights as the package asks for them: a wider name that a person typed would let a later version ask for more without a question.
        PackageEntry checkedEntry = entry with { Accepted = [.. rights.Where(right => !RightLevels.NeedsAcceptance(right, all)).Select(static right => right.Name).Order(StringComparer.Ordinal)] };
        set = set with { Packages = [.. set.Packages.Select(package => package.Id == entry.Id ? checkedEntry : package)] };
        return new Candidate(set, checkedEntry, installed?.Version ?? check.ImageVersion, check, [.. check.Errors]);
    }

    /// <summary>Finds who vouches for a package: the trusted owner with the highest level among those that nuget.org has signed.</summary>
    private static string? FindSource(PackageContent content, PackagesInfo info, out string? problem)
    {
        problem = content.Signature.Problem;
        if (content.Signature.Signer is not { } signer) return null;
        TrustedOwner? owner = signer.Owners.Select(info.Trust.FindOwner).OfType<TrustedOwner>().MaxBy(static owner => owner.Level);
        if (owner is not null) return PackageSource.FromOwner(owner.Name);
        problem = signer.Owners.Length == 0 ? "nuget.org names no owner in its signature" : $"its owners on nuget.org ({string.Join(", ", signer.Owners)}) are not trusted by this image";
        return null;
    }

    private static string DescribeTrust(PackagesInfo info, bool strict)
    {
        string owners = info.Trust.Owners.Length == 0 ? "This image trusts no owner of packages on nuget.org" : $"This image trusts the packages of {string.Join(", ", info.Trust.Owners.Select(static owner => $"{owner.Name} ({owner.Level})"))} on nuget.org";
        string pc = strict ? $"the setting {PackageLayout.UpdateService}:{StrictSetting} is 1" : "it is a release image";
        return $"{owners}, and none from the PC, because {pc}. Another owner needs [assembly: TrustedOwner(\"<name>\", <level>)] in the project of the image.";
    }

    private void Extract(PackageArchive archive, PackageContent content, PackageEntry entry, Watched<UpdateState>? operation, CancellationToken cancellationToken)
    {
        long free = FreeSpace(context.StateDirectory);
        if (content.Length + SpareSpace > free)
            throw new JsonRpcException(UpdateErrorCodes.Refused, $"{entry.Id} {entry.Version} needs {content.Length} bytes, and the disk has {free} free, of which {SpareSpace} stay free. Remove a package, or free some space.");
        string temporary = Store.CreateTemporaryFolder();
        try
        {
            PackageReader.Extract(archive, content, temporary, operation is null || content.Length == 0 ? null : written => operation.Value = operation.Value with { Percent = (int)(written * 100 / content.Length) }, cancellationToken);
            Store.Keep(temporary, entry);
        }
        catch (Exception exception)
        {
            // A step that fails takes its files with it: a full disk would stay full for all services.
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
            if (exception is InvalidDataException) throw new JsonRpcException(UpdateErrorCodes.Refused, $"The file {entry.Sha256} is not a package that this machine can install: {exception.Message}");
            if (exception is IOException) throw new JsonRpcException(UpdateErrorCodes.Refused, $"The disk cannot keep {entry.Id} {entry.Version}: {exception.Message}. Remove a package, or free some space.");
            throw;
        }
    }

    private static long GetFreeSpace(string folder)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    /// <summary>Gets a copy of a file from the PC. The copy stays until the next one, so that a check and the installation after it read the same bytes.</summary>
    private async Task<string> GetFileAsync(string sha256, CancellationToken cancellationToken)
    {
        string path = Store.GetIncomingPath(sha256);
        if (File.Exists(path)) return path;
        IDevlink link = devlink ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "This image has no door for the PC (melody.devlink), so the machine has no files from it.");
        OwnedFd descriptor;
        try
        {
            descriptor = await link.OpenFileAsync(sha256, cancellationToken);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine has no file {sha256} from the PC. Send the package first (PUT /files/<sha256>), as 'melody install' does.");
        }
        using (descriptor) return await Task.Run(() =>
        {
            using Stream source = OpenDescriptor(descriptor);
            long length = source.CanSeek ? source.Length : 0, free = FreeSpace(context.StateDirectory);
            if (length + SpareSpace > free)
                throw new JsonRpcException(UpdateErrorCodes.Refused, $"The package has {length} bytes, and the disk has {free} free, of which {SpareSpace} stay free. Remove a package, or free some space.");
            try
            {
                return Store.CopyIncoming(source, sha256, PackageArchive.MaxFileLength, cancellationToken);
            }
            catch (InvalidDataException exception)
            {
                throw new JsonRpcException(UpdateErrorCodes.Refused, exception.Message);
            }
        }, cancellationToken);
    }

    private async Task<PackagesInfo> GetStoredInfoAsync(CancellationToken cancellationToken)
    {
        PackagesInfo info = await AskSystemAsync(() => packages.GetInfoAsync(cancellationToken));
        return info.IsStored ? info : throw new JsonRpcException(UpdateErrorCodes.NoDisk, "The machine runs without its disk, so nobody knows which packages are installed. Repair or prepare the disk in the rescue mode.");
    }

    /// <summary>
    /// Asks System for a caller that waits for the answer. An error of System becomes one of this service, with the same message, which System writes for a person: an exception that a client has
    /// received becomes <see cref="JsonRpcErrorCodes.InternalError"/> when it escapes.
    /// </summary>
    private static async Task<T> AskSystemAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (JsonRpcException exception)
        {
            throw new JsonRpcException(exception.Code switch
            {
                PackagesErrorCodes.Busy => UpdateErrorCodes.Busy,
                PackagesErrorCodes.Refused => UpdateErrorCodes.Refused,
                < 0 => exception.Code,
                // Another code of System means something else here, such as NoDisk.
                _ => JsonRpcErrorCodes.WrongState,
            }, exception.Message, exception);
        }
    }

    private static void CheckHash(string sha256)
    {
        if (!FileHash.IsValid(sha256)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{PackageText.Show(sha256)}' is not a SHA-256: 64 hexadecimal digits in lower case.");
    }

    /// <summary>Marks the service as busy, or refuses when it is.</summary>
    private void Enter(string what)
    {
        if (_busy is { } busy) throw new JsonRpcException(UpdateErrorCodes.Busy, $"The service {busy} now. Try again when it has ended.");
        _busy = what;
    }

    /// <summary>Marks the service as busy while it prepares an operation, then starts it. A second call is refused from the beginning, so that it never reads what the first one changes.</summary>
    private async Task<int> StartAsync(string what, Func<Task<OperationStart>> prepare)
    {
        Enter(what);
        OperationStart start;
        try
        {
            start = await prepare();
        }
        catch
        {
            _busy = null;
            throw;
        }
        return Start(start.Title, start.Work);
    }

    /// <summary>Starts an operation, which goes on without the caller. The service is busy already.</summary>
    private int Start(string title, Func<Watched<UpdateState>, CancellationToken, Task> work)
    {
        int id = _nextOperation++;
        _busy = $"runs the operation {id.ToString(CultureInfo.InvariantCulture)} ({title})";
        var operation = new Watched<UpdateState>(new UpdateState(id, title, DeploymentResult.Running, UpdateSteps.Checking, 0, false, null));
        _operations[id] = operation;
        _ended.Enqueue(id);
        while (_ended.Count > KeptOperations) _operations.Remove(_ended.Dequeue());
        context.RunInBackground(async stopping =>
        {
            try
            {
                await work(operation, stopping);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stopping.IsCancellationRequested)
            {
                if (exception is not (UpdateException or JsonRpcException)) context.Log.Error($"The operation {id} ({title}) has failed: {exception.ToString()}");
                operation.Value = operation.Value with { Result = DeploymentResult.Undone, Step = UpdateSteps.Done, NeedsConfirmation = false, Error = exception.Message };
            }
            finally
            {
                if (operation.Value.Result == DeploymentResult.Running)
                    operation.Value = operation.Value with { Result = DeploymentResult.Undone, Step = UpdateSteps.Done, Error = "The service has stopped. ListPackagesAsync tells which set runs." };
                _busy = null;
            }
        });
        return id;
    }

    /// <summary>What an operation is called, and what it does.</summary>
    private sealed record OperationStart(string Title, Func<Watched<UpdateState>, CancellationToken, Task> Work);

    /// <summary>A package that was checked, and the set in which it would run.</summary>
    private sealed record Candidate(PackageSet Set, PackageEntry Package, string? InstalledVersion, PackageSetCheck Check, List<string> Errors);

    /// <summary>Ends an operation with a message for the person who started it.</summary>
    private sealed class UpdateException(string message) : Exception(message);

    /// <summary>System has not answered a change in time, so nobody knows which set runs.</summary>
    private sealed class UnansweredException(string message) : Exception(message);
}
