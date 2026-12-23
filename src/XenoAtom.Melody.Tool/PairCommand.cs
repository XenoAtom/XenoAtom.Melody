// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Tool;

/// <summary>What another PC has to know to let this one in.</summary>
/// <param name="Name">A name for this PC.</param>
/// <param name="Key">Its <see cref="PcKey.Hash"/>.</param>
/// <param name="Command">The command for a PC that the machine lets in already.</param>
internal sealed record PcIdentity(string Name, string Key, string Command);

/// <summary>A PC that a machine lets in now.</summary>
/// <param name="Pc">Its name.</param>
/// <param name="Device">The name of the machine.</param>
/// <param name="Command">The command for the PC that was added.</param>
internal sealed record AddedPc(string Pc, string Device, string Command);

/// <summary>The commands <c>melody pair</c>. The keys are public, so they can be sent in any way that shows who has written them.</summary>
internal static class PairCommand
{
    public static Task<int> ShowAsync(ToolRun run)
    {
        using PcKey key = PcKey.LoadOrCreate();
        string name = GetName(Environment.MachineName);
        run.Write(new PcIdentity(name, key.Hash, $"melody pair add {key.Hash} --name {name}"), ToolJson.Indented.PcIdentity, static pc => $"""
            The key of this PC is {pc.Key}.
            A PC that the machine lets in already adds this one with:
              {pc.Command}
            """);
        return Task.FromResult(0);
    }

    public static async Task<int> AddAsync(ToolRun run, string key, string? name)
    {
        if (name is null) throw new MelodyDeviceException("The PC needs a name.", "Give it one, for example with '--name laptop'.");
        MelodyDevice device = await run.ConnectAsync();
        await device.AddPcAsync(name, key, run.CancellationToken);
        run.Write(new AddedPc(name, device.Name, GetJoinCommand(device.Device)), ToolJson.Indented.AddedPc, static added => $"""
            {added.Device} lets {added.Pc} in now. Type this on {added.Pc}:
              {added.Command}
            """);
        return 0;
    }

    public static async Task<int> JoinAsync(ToolRun run, string machineKey, string? name, string? address, bool replaces)
    {
        if (name is null) throw new MelodyDeviceException("The machine needs a name.", "Give it one, for example with '--name lab-pc'.");
        KnownDevice known = new DeviceStore().Join(name, machineKey, address, replaces);
        DeviceStatus status = await run.Choose(known.Name).GetStatusAsync(run.CancellationToken);
        run.Write(status, ToolJson.Indented.DeviceStatus, ToolText.Format);
        return status.IsOnline ? 0 : 1;
    }

    public static async Task<int> ListAsync(ToolRun run)
    {
        MelodyDevice device = await run.ConnectAsync();
        using PcKey key = PcKey.LoadOrCreate();
        run.Write(await device.Open<IDevlink>().ListPcsAsync(run.CancellationToken), ToolJson.Indented.PairedPcArray, pcs => ToolText.Format(pcs, key.Hash));
        return 0;
    }

    public static async Task<int> RemoveAsync(ToolRun run, string name)
    {
        MelodyDevice device = await run.ConnectAsync();
        await device.RemovePcAsync(name, run.CancellationToken);
        run.Tell($"{device.Name} does not let {name} in any more.");
        return 0;
    }

    /// <summary>Gets the command with which another PC gets to know a machine. The address helps where a network does not tell the name of the machine.</summary>
    private static string GetJoinCommand(KnownDevice device)
    {
        string command = $"melody pair join {device.MachineKey} --name {device.Name}";
        // An address with the number of a network card means nothing on another PC.
        if ((device.Address == PairingFile.GetHostName(device.MachineKey) && device.Port == KnownDevice.DefaultPort) || device.Address.Contains('%')) return command;
        return $"{command} --address {(device.Address.Contains(':') ? $"[{device.Address}]" : device.Address)}:{device.Port}";
    }

    /// <summary>Makes a name for a PC that a machine accepts from the one that it has.</summary>
    internal static string GetName(string machineName)
    {
        string name = string.Concat(machineName.ToLowerInvariant().Where(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')).TrimStart('-', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        return PairingFile.IsValidName(name) ? name : "pc";
    }
}
