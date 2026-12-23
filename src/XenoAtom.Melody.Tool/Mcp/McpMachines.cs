// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool.Mcp;

/// <summary>The machines that one agent works with. They keep their connections between two calls.</summary>
internal sealed class McpMachines : IAsyncDisposable
{
    private const int MaxClientNameLength = 60;

    private static readonly TimeSpan s_timeForRelease = TimeSpan.FromSeconds(2);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, MelodyDevice> _machines = [];
    private readonly List<MelodyDevice> _ended = [];
    private PcKey? _key;

    /// <summary>Gets or sets what gives the name of the agent. It is known after the first message.</summary>
    public Func<string?> GetClientName { get; set; } = static () => null;

    /// <summary>Gets the machines that this PC knows.</summary>
    public DeviceStore Store { get; } = new();

    /// <summary>Gets the key of this PC.</summary>
    public PcKey Key
    {
        get
        {
            lock (_gate) return _key ??= PcKey.LoadOrCreate();
        }
    }

    /// <summary>Gets a machine.</summary>
    /// <param name="name">Its name, or <see langword="null"/> when only one runs.</param>
    /// <exception cref="MelodyDeviceException">There is no such machine.</exception>
    public MelodyDevice Get(string? name)
    {
        KnownDevice known = Store.Choose(string.IsNullOrEmpty(name) ? null : name);
        PcKey key = Key;
        lock (_gate)
        {
            if (_machines.TryGetValue(known.Name, out MelodyDevice? machine))
            {
                // It follows a new address by itself.
                if (machine.Device == known with { Address = machine.Device.Address, Port = machine.Device.Port }) return machine;
                _ended.Add(machine); // It was started again, so it has another process. A call can still wait for the old one.
            }
            return _machines[known.Name] = new MelodyDevice(known, key, new MelodyDeviceOptions { Owner = GetOwner(), Store = Store });
        }
    }

    /// <summary>Lets others use the machines, and closes the connections.</summary>
    public async ValueTask DisposeAsync()
    {
        using var time = new CancellationTokenSource(s_timeForRelease);
        await Task.WhenAll(_machines.Values.Where(static machine => machine.Device.IsPossible).Select(async machine =>
        {
            try
            {
                await machine.ReleaseAsync(time.Token);
            }
            catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
            {
                // The claim ends by itself.
            }
        }));
        foreach (MelodyDevice machine in _machines.Values.Concat(_ended)) await machine.DisposeAsync();
        _key?.Dispose();
    }

    /// <summary>Names the agent for the others. Two of the same kind have different processes.</summary>
    private string GetOwner()
    {
        string client = ToolText.Clean(GetClientName() ?? "an agent").ReplaceLineEndings(" ");
        return $"{(client.Length > MaxClientNameLength ? client[..MaxClientNameLength] : client)} ({Environment.UserName} on {Environment.MachineName}, process {Environment.ProcessId})";
    }
}
