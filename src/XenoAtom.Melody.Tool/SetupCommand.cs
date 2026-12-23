// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// <c>melody setup</c>: installs the system that runs from a stick on a disk of the machine. It is the only command that erases a disk, so a person at a terminal has to choose the disk and to type its
/// name. No option does that for them.
/// </summary>
internal static class SetupCommand
{
    private const string NothingChanged = "Nothing was changed.";

    /// <param name="run">The run of the command.</param>
    /// <param name="connectAsync">Connects to the machine. It is not called when nobody can answer the questions.</param>
    internal static async Task<int> RunAsync(ToolRun run, Func<Task<MelodyDevice>> connectAsync)
    {
        if (!run.CanAsk) throw new MelodyDeviceException("This command erases a disk, so it asks a person, and nobody can answer here.", "Run 'melody setup' at a terminal, without '--json'. No option answers its questions.");
        MelodyDevice device = await connectAsync();
        CancellationToken cancellationToken = run.CancellationToken;
        DiskInfo[] disks = await device.Open<IStorage>().ListDisksAsync(cancellationToken);
        string[] names = GetNames(disks);
        run.Tell(ToolText.Format(disks, names));
        if (!disks.Any(CanBeChosen)) throw new MelodyDeviceException($"{device.Name} has no other disk on which the system can be installed.", $"'melody hardware --device {device.Name}' shows a card for disks that does not work.");

        string answer = (await run.AskForTextAsync("Disk:"))?.Trim() ?? "";
        if (answer.Length == 0) return Stop(run);
        if (!int.TryParse(answer, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number < 1 || number > disks.Length)
            throw new MelodyDeviceException($"There is no disk '{answer}' in the list.", $"{NothingChanged} Run 'melody setup' again, and give the number at the begin of a line.");
        (DiskInfo disk, string name) = (disks[number - 1], names[number - 1]);
        if (!CanBeChosen(disk))
            throw new MelodyDeviceException(disk.IsBootDisk ? $"{device.Name} was started from \"{name}\", so this disk stays as it is." : $"Nothing can be written to \"{name}\".", $"{NothingChanged} Choose another disk.");
        if (disk.Id is null) throw new MelodyDeviceException($"{device.Name} cannot tell this disk from another one, because its system is too old.", $"{NothingChanged} Start the machine from a new stick.");

        run.Tell(disk.HasSystemPartitions ? $"\"{name}\" is already prepared for Melody. The installation goes on when there is no system on it." : $"Everything on \"{name}\" will be lost.");
        // Exactly this name: a person who types something else can mean another disk.
        if (await run.AskForTextAsync("Type this name to go on:") != name) return Stop(run);

        await device.ClaimAsync(cancellationToken);
        if (disk.HasSystemPartitions) await CheckAsync(device, disk, cancellationToken);
        else await PrepareAsync(run, device, disk, cancellationToken);
        UpdateState state = await device.InstallToDiskAsync(disk.Path, ToolText.CreateProgress(text => run.Tell($"  {text}")), cancellationToken);
        run.Write(state, ToolJson.Indented.UpdateState, ToolText.Format);
        if (state.Result != DeploymentResult.Done) return 1;

        // Not before: the system that runs is on the stick, and still reads files from it.
        run.Tell("Remove the stick as soon as the machine starts again, and not before.");
        if (!await run.AskAsync($"Start {device.Name} again now?"))
        {
            run.Tell($"The new system starts with the next start of the machine, for example with 'melody power reboot --device {device.Name}'.");
            return 0;
        }
        return await MelodyTool.WaitForStartAsync(run, device, device.RebootAsync(cancellationToken));
    }

    private static bool CanBeChosen(DiskInfo disk) => disk is { IsBootDisk: false, IsReadOnly: false };

    private static int Stop(ToolRun run)
    {
        run.Tell(NothingChanged);
        return 1;
    }

    /// <summary>Gives each disk a name that no other one has, and that everybody can type.</summary>
    internal static string[] GetNames(DiskInfo[] disks)
    {
        string[] models = [.. disks.Select(static disk => string.Join(' ', new string([.. ToolText.Clean(disk.Model).Select(static c => c is > ' ' and <= '~' ? c : ' ')]).Split(' ', StringSplitOptions.RemoveEmptyEntries)))];
        string[] names = [.. disks.Select((disk, index) =>
        {
            if (models[index].Length == 0) return GetFileName(disk);
            DiskInfo[] same = [.. disks.Where((_, other) => models[other].Equals(models[index], StringComparison.OrdinalIgnoreCase))];
            if (same.Length == 1) return models[index];
            // The serial number is printed on the disk. The end of the path says only in which order the kernel has found them.
            bool haveSerials = same.All(static other => other.Serial is { Length: > 0 } serial && serial.All(static c => c is > ' ' and <= '~')) && same.DistinctBy(static other => other.Serial, StringComparer.OrdinalIgnoreCase).Count() == same.Length;
            return $"{models[index]} {(haveSerials ? disk.Serial : GetFileName(disk))}";
        })];

        // A disk can call itself as it likes, also as another one.
        return names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Length ? names : [.. disks.Select(static disk => disk.Path)];

        static string GetFileName(DiskInfo disk) => disk.Path[(disk.Path.LastIndexOf('/') + 1)..];
    }

    /// <summary>Partitions and formats the disk that the person has named. When its path belongs to another disk now, the machine refuses.</summary>
    private static async Task PrepareAsync(ToolRun run, MelodyDevice device, DiskInfo disk, CancellationToken cancellationToken)
    {
        string? last = null;
        try
        {
            await foreach (PrepareProgress progress in device.Open<IStorage>().PrepareDiskAsync(disk.Path, new PrepareOptions(EraseExisting: true) { WithSystem = true, Id = disk.Id }, cancellationToken))
            {
                if (progress.Step != last && progress.Step != PrepareSteps.Done) run.Tell(ToolText.Clean($"  {progress.Step}"));
                last = progress.Step;
            }
        }
        catch (JsonRpcException exception) when (exception.Code is StorageErrorCodes.DiskProtected or StorageErrorCodes.PreparationFailed or JsonRpcErrorCodes.NotFound or JsonRpcErrorCodes.WrongState)
        {
            throw new MelodyDeviceException(exception.Message, exception.Code == StorageErrorCodes.PreparationFailed ? "The disk does not start. Run 'melody setup' again." : $"{NothingChanged} 'melody setup' shows the disks of now.", exception);
        }
        if (last != PrepareSteps.Done) throw new MelodyDeviceException($"{device.Name} has not finished the preparation of the disk.", "The disk does not start. Run 'melody setup' again.");
    }

    /// <summary>Checks that a disk that is not prepared again is still the one that the person has named.</summary>
    private static async Task CheckAsync(MelodyDevice device, DiskInfo disk, CancellationToken cancellationToken)
    {
        DiskInfo[] now = await device.Open<IStorage>().ListDisksAsync(cancellationToken);
        if (!now.Any(other => other.Path == disk.Path && other.Id == disk.Id)) throw new MelodyDeviceException($"{disk.Path} is not the disk anymore that you have chosen, or somebody has changed it since.", $"{NothingChanged} 'melody setup' shows the disks of now.");
    }
}
