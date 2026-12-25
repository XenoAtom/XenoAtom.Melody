// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Reflection;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What the report says about the machine itself.</summary>
/// <param name="GenerationId">The generation of System.</param>
/// <param name="KernelRelease">The release of the kernel.</param>
/// <param name="RescueReason">Why the normal system does not run, or <see langword="null"/> when it does.</param>
/// <param name="Delay">How long a PC has had time to connect.</param>
internal sealed record MachineReportHeader(string GenerationId, string KernelRelease, string? RescueReason, TimeSpan Delay);

/// <summary>
/// Writes what a person needs to understand why no PC reaches this machine to the first partition of its stick, which every PC can read: the network, the hardware, the services and the warnings.
/// </summary>
/// <param name="manager">Has the services and the loop.</param>
/// <param name="system">Connects System with the services.</param>
/// <param name="machine">Has the name of the machine.</param>
/// <param name="header">What the report says about the machine itself.</param>
/// <param name="write">Writes the report, on the thread pool. It returns <see langword="false"/> when the machine has no place for it.</param>
/// <param name="time">The clock.</param>
internal sealed class MachineReport(ServiceManager manager, SystemClient system, MachineService machine, MachineReportHeader header, Func<string, bool> write, TimeProvider time)
{
    /// <summary>The service that knows whether a PC is connected.</summary>
    internal const string DevlinkService = "melody.devlink";

    /// <summary>How long one part of the report can take. A service that hangs is a reason to have the other parts.</summary>
    internal static readonly TimeSpan PartLimit = TimeSpan.FromSeconds(10);

    /// <summary>The time until it asks again, after the service has ended.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private const int MaxWarnings = 200;

    private static readonly Logger Log = LogManager.GetLogger("report");

    /// <summary>Waits for a PC, and writes the report when none comes. On the loop. It never throws.</summary>
    internal async Task RunAsync()
    {
        try
        {
            if (await HasPcAsync()) return;
            string report = await CreateAsync();
            if (await Task.Run(() => write(report))) Log.Info($"No PC has connected for {header.Delay.TotalSeconds:0} seconds. The file {SystemDiskLayout.ReportFile} on the first partition of the stick tells about the network, the hardware and the warnings of this machine. Windows can read it.");
        }
        catch (Exception exception)
        {
            Log.Error(exception, "The report about this machine cannot be written.");
        }
    }

    /// <summary>Writes a report to the stick that the machine was started from. The drivers of FAT are already loaded.</summary>
    /// <param name="espPartition">The partition that the boot loader was started from.</param>
    /// <param name="report">The report.</param>
    /// <returns><see langword="false"/> without a stick. Windows does not show the first partition of another disk, so nobody would find the report there.</returns>
    internal static bool Write(Guid espPartition, string report)
    {
        if (SystemCopies.FindDisk(BlockDeviceDiscovery.EnumerateDisks(), espPartition) is not { } disk || disk.Inspection.Partitions[0] is not { } partition || partition.TypeGuid != GptDiskFormatter.BasicDataTypeGuid) return false;
        using EspVolume esp = EspVolume.Open(BlockDeviceDiscovery.GetPartitionDevicePath(disk.DevicePath, partition.PartitionNumber), readOnly: false);
        esp.ReplaceFile(SystemDiskLayout.ReportFile, Encoding.UTF8.GetBytes(report));
        return true;
    }

    private async Task<bool> HasPcAsync()
    {
        using var limit = new CancellationTokenSource(header.Delay, time);
        while (true)
        {
            try
            {
                if (await AskAsync<IDevlink, bool>(async devlink =>
                {
                    await foreach (DevlinkSession[] sessions in devlink.WatchSessionsAsync(limit.Token))
                    {
                        if (sessions.Length > 0) return true;
                    }
                    return false;
                })) return true;
            }
            catch (Exception exception) when (exception is JsonRpcException or LinuxException or OperationCanceledException)
            {
                // The service has ended, or does not start. The report says why.
            }

            if (limit.IsCancellationRequested) return false;
            await Task.Delay(RetryDelay, time);
        }
    }

    private async Task<string> CreateAsync()
    {
        var text = new StringBuilder();
        string title = $"Report of the machine '{machine.State.Name}'";
        text.Append(title).Append('\n').Append('=', title.Length).Append("\n\n");
        text.Append(CultureInfo.InvariantCulture, $"Written {time.GetUtcNow():yyyy-MM-dd HH:mm:ss} UTC by the clock of the machine, {Environment.TickCount64 / 1000} seconds after its start.\n");
        text.Append($"Melody {typeof(MelodySharedFrameworkInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0]}, generation {header.GenerationId}, Linux {header.KernelRelease}\n\n");
        if (header.RescueReason is { } reason) text.Append($"The normal system does not run: {reason}\nThis is the rescue mode, with only a few services.\n\n");
        text.Append($"Melody has started, but no PC has connected with it in the first {header.Delay.TotalSeconds:0} seconds. It still can. This file does not change then.\n");

        await AppendAsync("Network", () => AskAsync<INetwork, string>(async network => FormatNetwork(await network.GetStateAsync(GetLimit()))));
        await AppendAsync("Hardware", () => AskAsync<IDevices, string>(async devices =>
        {
            var all = new List<DeviceEntry>();
            await foreach (DeviceEntry device in devices.ListAsync(GetLimit())) all.Add(device);
            return $"'!' is a device that does not work, and why.\n\n{HardwareDevice.Format(HardwareDevice.From(all))}";
        }));
        await AppendAsync("Services", () => Task.FromResult(FormatServices()));
        await AppendAsync("Warnings and errors since the start", () => AskAsync<ILog, string>(async log =>
        {
            var lines = new StringBuilder();
            await foreach (LogEntry entry in log.QueryAsync(new LogQuery(Level: LogLevel.Warn, Count: MaxWarnings), GetLimit())) AppendEntry(lines, entry);
            return lines.Length > 0 ? lines.ToString() : "There are none.";
        }));
        return Clean(text);

        async Task AppendAsync(string name, Func<Task<string>> create)
        {
            text.Append('\n').Append(name).Append('\n').Append('-', name.Length).Append("\n\n");
            try
            {
                text.Append((await create()).TrimEnd('\n')).Append('\n');
            }
            catch (Exception exception) when (exception is JsonRpcException or LinuxException or OperationCanceledException)
            {
                text.Append($"Not available: {(exception is OperationCanceledException ? $"there was no answer for {PartLimit.TotalSeconds:0} seconds." : exception.Message)}\n");
            }
        }
    }

    // The timer of the source ends with it.
    private CancellationToken GetLimit() => new CancellationTokenSource(PartLimit, time).Token;

    /// <summary>Tells how a PC could reach the machine, or what is missing for that.</summary>
    internal static string FormatNetwork(NetworkState state)
    {
        if (state.Cards.Length == 0) return "There is no network card that works. Look for it under 'Hardware': it has no driver, or its driver has a problem.";
        var text = new StringBuilder();
        if (Array.TrueForAll(state.Cards, static card => !card.HasCable)) text.Append("No network card has a cable, or the other end of the cable is off.\n\n");
        else if (Array.TrueForAll(state.Cards, static card => card.Addresses.Length == 0)) text.Append("No network card has an address.\n\n");
        foreach (NetworkCard card in state.Cards)
        {
            text.Append($"{card.Name} ({card.HardwareAddress}): {(card.HasCable ? "has a cable" : "no cable")}");
            foreach (string address in card.Addresses) text.Append($"\n  address  {address}{(address == card.Addresses[0] && card.Source is { } source ? $"  ({source})" : "")}");
            if (card.Gateway is { } gateway) text.Append($"\n  router   {gateway}");
            if (card.Problem is { } problem) text.Append($"\n  problem  {problem}");
            text.Append('\n');
        }
        return text.ToString();
    }

    private string FormatServices()
    {
        ServiceStatus[] services = manager.List();
        int width = services.Select(static service => service.Id.Length).DefaultIfEmpty().Max();
        return string.Join('\n', services.Select(service => $"{service.Id.PadRight(width)}  {service.State}{(manager.Explain(service.Id, waitingConnections: 0).LastFailure is { } failure ? $". The last failure: {failure}" : "")}"));
    }

    private static void AppendEntry(StringBuilder text, LogEntry entry)
    {
        text.Append(CultureInfo.InvariantCulture, $"{entry.Uptime.TotalSeconds,9:0.000} {entry.Level.ToShortString()} {entry.Component}: {Indent(entry.Text)}\n");
        if (entry.Exception is { } exception) text.Append($"          {Indent(exception)}\n");

        static string Indent(string text) => text.TrimEnd().ReplaceLineEndings("\n          ");
    }

    /// <summary>Gives the text the line breaks of Windows, and removes what controls a terminal: the messages of a service and the names of a device can have it.</summary>
    private static string Clean(StringBuilder text)
    {
        var clean = new StringBuilder(text.Length + text.Length / 32);
        foreach (ReadOnlyMemory<char> chunk in text.GetChunks())
        {
            foreach (char c in chunk.Span)
            {
                if (c == '\n') clean.Append('\r').Append('\n');
                else if (!char.IsControl(c)) clean.Append(c);
            }
        }
        return clean.ToString();
    }

    private async Task<TResult> AskAsync<T, TResult>(Func<T, Task<TResult>> ask) where T : class
    {
        JsonRpcConnection connection = system.Open<T>();
        try
        {
            return await ask(connection.GetClient<T>());
        }
        finally
        {
            _ = connection.CloseAsync();
        }
    }
}
