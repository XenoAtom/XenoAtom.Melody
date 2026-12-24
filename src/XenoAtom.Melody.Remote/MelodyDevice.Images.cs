// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Remote;

/// <summary>How a new image got onto the machine, and how long each part took.</summary>
/// <param name="System">The copies of the system after it.</param>
/// <param name="SentFiles">How many of the three files the machine did not have yet.</param>
/// <param name="Send">The time to read the files, and to send them.</param>
/// <param name="Write">The time to check the image, and to write the other copy.</param>
/// <param name="Verify">The time to read the other copy back.</param>
/// <param name="Restart">The time from the order to restart until the new copy has answered.</param>
/// <param name="Confirm">The time to tell the new copy that the PC reaches it.</param>
/// <param name="Trial">The time from the confirmation until the new copy is the default, because all of it has worked for some time.</param>
/// <param name="Total">The time of all of it.</param>
public sealed record ImageUpdate(SystemVersions System, int SentFiles, TimeSpan Send, TimeSpan Write, TimeSpan Verify, TimeSpan Restart, TimeSpan Confirm, TimeSpan Trial, TimeSpan Total);

public sealed partial class MelodyDevice
{
    /// <summary>The step of an image that is before those of <see cref="UpdateSteps"/>, and the two that are after them.</summary>
    private const string SendingStep = "sending", ConfirmingStep = "confirming", TrialStep = "on trial";

    /// <summary>Gets how long a machine can be away while it tries another copy. A copy that does not work takes 90 seconds until the machine gives up, and then the old one starts.</summary>
    internal TimeSpan MaxTrial { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Gets the two copies of the system on the disk.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The copies, and how the last trial of one has ended.</returns>
    /// <exception cref="MelodyDeviceException">The machine was not started from a disk with two copies, or cannot tell.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken = default) => AskUpdateAsync(update => update.GetSystemAsync(cancellationToken), cancellationToken);

    /// <summary>
    /// Writes an image into the copy of the system that does not run, restarts the machine with it, tells the new copy that the PC still reaches it, and waits until the new copy is the default.
    /// When the new copy does not work or cannot be reached, the machine goes back to the old one by itself, and this is an error.
    /// </summary>
    /// <param name="folder">The output folder of the builder, with <c>image.json</c> and the three files that it describes.</param>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. The machine goes on, and goes back to the old copy when nobody confirms the new one.</param>
    /// <returns>The copies after it, with the new copy as the default, and the time of each part.</returns>
    /// <exception cref="MelodyDeviceException">The image is not complete, the machine does not accept it, or the new copy does not work.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task<ImageUpdate> InstallImageAsync(string folder, Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        TimeProvider time = TimeProvider.System;
        long start = time.GetTimestamp();
        // Before anything is sent: a machine without two copies does not need the files.
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        SystemVersions before = await GetSystemAsync(cancellationToken).ConfigureAwait(false);
        onProgress?.Invoke(new UpdateProgress(SendingStep, 0));
        (ImageFiles image, RemoteFile[] files) = await Task.Run(() => ReadImage(folder), cancellationToken).ConfigureAwait(false);
        if (onProgress is not null && await DescribeLostAddressAsync(image, cancellationToken).ConfigureAwait(false) is { } warning) onProgress(new UpdateProgress(SendingStep, 0) { Warning = warning });
        int sentFiles = await SendAsync(files, cancellationToken).ConfigureAwait(false);

        long sent = time.GetTimestamp(), verifying = 0, lastSeen = 0;
        int operation = await AskUpdateAsync(update => update.InstallImageAsync(image, cancellationToken), cancellationToken).ConfigureAwait(false);
        UpdateState? last = await FollowUpdateAsync(operation, MaxTrial, state =>
        {
            lastSeen = time.GetTimestamp();
            if (state.Step == UpdateSteps.Verifying && verifying == 0) verifying = lastSeen;
            onProgress?.Invoke(new UpdateProgress(state.Step, state.Percent));
        }, cancellationToken).ConfigureAwait(false);
        if (last is { Result: DeploymentResult.Undone }) throw new MelodyDeviceException($"The image was not installed: {last.Error}", $"{Name} runs the copy {before.Running} as before.");

        // Without a last state, the restart was faster than the answer, or only the service has started again.
        if (lastSeen == 0) lastSeen = time.GetTimestamp();
        if (verifying == 0) verifying = lastSeen;
        (SystemVersions system, long reached, long confirmed) = await ConfirmOtherCopyAsync(before, isOrdered: last is not null, onProgress, cancellationToken).ConfigureAwait(false);
        long end = time.GetTimestamp();
        return new ImageUpdate(system, sentFiles, time.GetElapsedTime(start, sent), time.GetElapsedTime(sent, verifying), time.GetElapsedTime(verifying, lastSeen), time.GetElapsedTime(lastSeen, reached),
            time.GetElapsedTime(reached, confirmed), time.GetElapsedTime(confirmed, end), time.GetElapsedTime(start, end));
    }

    /// <summary>
    /// Restarts the machine with the other copy of the system, which was the running one before the last update, tells it that the PC still reaches it, and waits until it is the default.
    /// </summary>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. The machine goes on, and comes back to the copy of now when nobody confirms the other one.</param>
    /// <returns>The copies after it, with the other copy as the default.</returns>
    /// <exception cref="MelodyDeviceException">The other copy cannot start, or does not work.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task<SystemVersions> RollBackImageAsync(Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        SystemVersions before = await GetSystemAsync(cancellationToken).ConfigureAwait(false);
        onProgress?.Invoke(new UpdateProgress(UpdateSteps.Restarting, 0));
        try
        {
            await AskUpdateAsync(async update =>
            {
                await update.RollBackImageAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.MayHaveRun && IsLost(exception))
        {
            // The service that answers ends too, and the connection with it. The start tells whether it has worked.
        }
        return (await ConfirmOtherCopyAsync(before, isOrdered: true, onProgress, cancellationToken).ConfigureAwait(false)).System;
    }

    /// <summary>
    /// Installs the system that runs, for example from a USB stick, on another disk of the machine. It erases nothing: <see cref="IStorage.PrepareDiskAsync"/> has to prepare the disk before, and only a
    /// person decides that.
    /// </summary>
    /// <param name="disk">The path of the disk, from <see cref="DiskInfo.Path"/>.</param>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait. An installation that has begun goes on.</param>
    /// <returns>The last state: <see cref="DeploymentResult.Done"/>, also with a <see cref="UpdateState.Warning"/>, or <see cref="DeploymentResult.Undone"/> with the reason.</returns>
    /// <exception cref="MelodyDeviceException">The installation could not begin, or its end is unknown.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task<UpdateState> InstallToDiskAsync(string disk, Action<UpdateProgress>? onProgress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(disk);
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        int operation = await AskUpdateAsync(update => update.InstallToDiskAsync(disk, cancellationToken), cancellationToken).ConfigureAwait(false);
        return await FollowUpdateAsync(operation, s_maxAbsence, state => onProgress?.Invoke(new UpdateProgress(state.Step, state.Percent)), cancellationToken).ConfigureAwait(false)
            ?? throw new MelodyDeviceException($"{Name} no longer knows the installation on {disk}, because {UpdateContract} has started again.", $"The disk does not start, or is complete. 'melody setup --device {Name}' goes on with it, and refuses a complete one.");
    }

    /// <summary>
    /// Tells that the machine loses its fixed address. Before the settings had groups, the address belonged to the first card. The new image wants to know the card, and only the running one can still tell which it is.
    /// </summary>
    private async Task<string?> DescribeLostAddressAsync(ImageFiles image, CancellationToken cancellationToken)
    {
        const string Group = "melody.network";
        JsonElement settings;
        try
        {
            // The contract of this program does not have this method any more.
            var listSettings = new JsonRpcDynamicMethod("melody.services/listSettings") { IsIdempotent = true };
            settings = await OpenDynamic("melody.services").CallAsync(listSettings, JsonElement.Parse($$"""{ "service": "{{Group}}" }"""), cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.MethodNotFound or JsonRpcErrorCodes.NotFound)
        {
            return null; // The machine already has settings with groups, or it has no network service.
        }
        if (Find("address") is not { } address) return null;

        NetworkState network = await Open<INetwork>().GetStateAsync(cancellationToken).ConfigureAwait(false);
        string card = Array.Find(network.Cards, static card => card.Source == "setting")?.HardwareAddress ?? "<hardware address>";
        string? gateway = Find("gateway");
        BootConfig boot = BootConfig.Parse(SystemImageInfo.Parse(Encoding.UTF8.GetBytes(image.ImageJson)).CommandLine);
        string? nextAddress = null, nextGateway = null;
        foreach (BootSetting setting in boot.Settings)
        {
            if (setting.Group != Group || SettingPath.Parse(setting.Path) is not ["cards", var key, var member]
                || !TextFormats.TryNormalize(TextFormat.HardwareAddress, key, out string normalized) || normalized != card) continue;
            if (member == "address") nextAddress = setting.Text;
            if (member == "gateway") nextGateway = setting.Text;
        }
        if (nextAddress == address && nextGateway == gateway) return null;

        string parameters = $"melody.set={Group}:cards/{card}/address={address}{(gateway is not null ? $" melody.set={Group}:cards/{card}/gateway={gateway}" : string.Empty)}";
        return $"{Name} has the fixed address {address} for its first card. A new image wants to know the card, and uses DHCP until then. To keep the address, build the image with the kernel parameters '{parameters}'. "
            + $"When the PC cannot reach the machine with the new image, the old one comes back.";

        string? Find(string name)
        {
            foreach (JsonElement setting in settings.EnumerateArray())
            {
                if (setting.GetProperty("name").GetString() == name) return setting.GetProperty("value").GetString() is { Length: > 0 } value ? value : null;
            }
            return null;
        }
    }

    /// <summary>Reads what the builder has written. The description stays as it is, because its signature covers each byte.</summary>
    private static (ImageFiles Image, RemoteFile[] Files) ReadImage(string folder)
    {
        const string NextStep = "Give the output folder of 'melody-builder dev --no-run' or 'melody-builder usb', and build the image again when a file is missing or was changed.";
        string path = Path.Combine(folder, SystemDiskLayout.ImageInfoFileName);
        if (!File.Exists(path)) throw new MelodyDeviceException($"'{folder}' has no {SystemDiskLayout.ImageInfoFileName}, so it is not an image.", NextStep);
        try
        {
            byte[] json = File.ReadAllBytes(path);
            SystemImageInfo info = SystemImageInfo.Parse(json);
            string signature = Path.Combine(folder, ImageSignature.FileName);
            return (new ImageFiles(Encoding.UTF8.GetString(json), File.Exists(signature) ? Encoding.UTF8.GetString(File.ReadAllBytes(signature)) : null),
                [Open(SystemDiskLayout.KernelFileName, info.Kernel), Open(SystemDiskLayout.InitramfsFileName, info.Initramfs), Open(SystemImageInfo.OsFileName, info.Os)]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new MelodyDeviceException($"The image in '{folder}' cannot be used: {exception.Message}", NextStep, exception);
        }

        RemoteFile Open(string name, SystemImageFile expected)
        {
            string file = Path.Combine(folder, name);
            using FileStream content = File.OpenRead(file);
            // An interrupted build leaves files of two images. The machine would only find it out after all of it was sent.
            if (content.Length != expected.Length || SystemImageFile.FromStream(content) != expected) throw new InvalidDataException($"{name} is not the file that {SystemDiskLayout.ImageInfoFileName} describes.");
            return new RemoteFile(file, expected.Length, expected.Sha256);
        }
    }

    /// <summary>
    /// Waits until the other copy of the system runs, confirms it over the connection that has found it, and waits until its trial is over: a copy that fails after the confirmation, for example
    /// because a service that its target requires never starts, brings the old copy back.
    /// </summary>
    /// <param name="before">The copies before the restart.</param>
    /// <param name="isOrdered">Whether it is certain that the machine restarts.</param>
    /// <param name="onProgress">Is told what happens, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The copies after it, when the other copy has answered, and when it had the confirmation.</returns>
    private async Task<(SystemVersions System, long Reached, long Confirmed)> ConfirmOtherCopyAsync(SystemVersions before, bool isOrdered, Action<UpdateProgress>? onProgress, CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp(), reached = 0, confirmed = 0;
        string problem = "it has not answered yet";
        MelodyDevice? link = null;
        try
        {
            while (true)
            {
                // Never the connection from before the restart, which can look alive for some seconds.
                link ??= new MelodyDevice(Device, _key, _options);
                try
                {
                    IUpdate update = link.Open<IUpdate>();
                    SystemVersions now = await update.GetSystemAsync(cancellationToken).ConfigureAwait(false);
                    if (now.Running != before.Running)
                    {
                        if (reached == 0)
                        {
                            reached = TimeProvider.System.GetTimestamp();
                            onProgress?.Invoke(new UpdateProgress(ConfirmingStep, 0));
                        }
                        if (now.Default == now.Running) return (now, reached, confirmed == 0 ? TimeProvider.System.GetTimestamp() : confirmed);
                        if (now.LastTrial is { HasFailed: false, WaitsForPc: true })
                        {
                            // Each time it waits: a confirmation that comes before has no effect, and a System that starts again during the trial waits again. The next look tells what it has done:
                            // the copy can also fail at once, and the machine go back to the old one.
                            await update.ConfirmAsync(cancellationToken).ConfigureAwait(false);
                            problem = $"the copy {now.Running} still waits for the confirmation of this PC";
                        }
                        else
                        {
                            if (confirmed == 0)
                            {
                                confirmed = TimeProvider.System.GetTimestamp();
                                onProgress?.Invoke(new UpdateProgress(TrialStep, 0));
                            }
                            problem = $"the copy {now.Running} is on trial until all of it has worked for some time";
                        }
                    }
                    else if (now.LastTrial is { HasFailed: true } failed && failed != before.LastTrial)
                    {
                        throw new MelodyDeviceException($"The copy {failed.Copy} does not work, or could not be reached in time. {Name} has gone back to the copy {now.Running} by itself.",
                            $"'melody logs --boot -1 --device {Name}' has the messages of the start that has failed, and 'melody crashes --device {Name}' lists the crashes.");
                    }
                    else if (!isOrdered && now.LastTrial == before.LastTrial)
                    {
                        throw new MelodyDeviceException($"{UpdateContract} has started again before the image was written completely. {Name} runs the copy {now.Running} as before.",
                            $"Do it again. 'melody services log {UpdateContract} --device {Name}' tells what has happened.");
                    }
                    else problem = $"it still runs the copy {now.Running}";
                }
                catch (JsonRpcException exception) when (Device.IsPossible)
                {
                    // It restarts. A service that is not there yet has many ways to say so.
                    problem = link.Explain(exception).Message;
                    await link.DisposeAsync().ConfigureAwait(false);
                    link = null;
                }

                if (TimeProvider.System.GetElapsedTime(start) > MaxTrial)
                {
                    throw new MelodyDeviceException(string.Create(CultureInfo.InvariantCulture, $"{Name} has not come back with the other copy of the system within {MaxTrial.TotalMinutes:0.#} minutes: {problem}"),
                        $"The machine goes back to the copy {before.Running} by itself when nobody confirms the other one. Try 'melody status --device {Name}' in a minute.{(Device.Vm is null ? "" : $" 'melody vm console --device {Name}' shows what it writes.")}");
                }
                // A trial takes some 30 seconds: a slower look costs less than half a second of its time.
                await Task.Delay(confirmed == 0 ? 100 : 400, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
        }
    }
}
