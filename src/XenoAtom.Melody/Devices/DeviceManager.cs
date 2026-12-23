// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Summary of the initial coldplug or the coldplug after reloading the module database.
/// </summary>
/// <param name="ColdplugWaves">Number of multi-wave sysfs coldplug convergence passes executed.</param>
/// <param name="ModaliasScanned">Distinct module aliases discovered by the sysfs scans of this pass.</param>
/// <param name="ModulesLoaded">Total number of kernel modules newly loaded (excluding already-loaded/built-in).</param>
/// <param name="ModulesFailed">Total number of module load failures.</param>
/// <param name="NodesConfigured">Distinct <c>/dev</c> names for which the sysfs scans applied a policy.</param>
/// <param name="SymlinksEnsured">Symlinks ensured the first time each name was configured in this pass.</param>
/// <param name="UeventSubscribed">Whether live <c>NETLINK_KOBJECT_UEVENT</c> hotplug monitoring is active.</param>
/// <param name="Warnings">Non-fatal diagnostic warnings.</param>
public sealed record DeviceManagerReport(
    int ColdplugWaves,
    int ModaliasScanned,
    int ModulesLoaded,
    int ModulesFailed,
    int NodesConfigured,
    int SymlinksEnsured,
    bool UeventSubscribed,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Plug-and-play Linux device manager replacing <c>udev</c>/<c>mdev</c> and <c>modprobe</c> with a pure C#
/// kernel uevent listener, <c>MODALIAS</c> autoloader (<see cref="KernelModuleDatabase"/> + <see cref="ModuleLoader"/>),
/// and least-privilege <c>/dev</c> permission &amp; symlink engine (<see cref="DeviceNodePolicyApplier"/>).
/// </summary>
public sealed class DeviceManager : IDisposable
{
    private const int MaxColdplugWaves = 5;

    private readonly UeventMonitor _ueventMonitor;
    private readonly ModuleLoader _moduleLoader;
    private readonly DeviceNodePolicyApplier _policyApplier;
    private static readonly Logger Log = LogManager.GetLogger("devices");

    // The coldplug that runs. Events and losses handled during it count in its report.
    private ColdplugPass? _coldplug;

    // Held while events are drained and while a sysfs snapshot is read and applied: an event handled between the two would be undone.
    private readonly object _hotplugLock = new();

    private string _sysfsRoot = "/sys";
    private string _devRoot = "/dev";
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="DeviceManager"/>.
    /// </summary>
    public DeviceManager(
        ModuleLoader? moduleLoader = null,
        DeviceNodePolicyApplier? policyApplier = null,
        UeventMonitor? ueventMonitor = null)
    {
        _moduleLoader = moduleLoader ?? new ModuleLoader();
        _policyApplier = policyApplier ?? new DeviceNodePolicyApplier();
        _ueventMonitor = ueventMonitor ?? new UeventMonitor();
        _ueventMonitor.UeventReceived += HandleLiveUevent;
        _ueventMonitor.DeviceChanged += HandleDeviceChanged;
        _ueventMonitor.EventsLost += ReconcileAfterLoss;
    }

    /// <summary>Gets the underlying <see cref="UeventMonitor"/>.</summary>
    public UeventMonitor UeventMonitor => _ueventMonitor;

    /// <summary>Gets the underlying <see cref="ModuleLoader"/>.</summary>
    public ModuleLoader ModuleLoader => _moduleLoader;

    /// <summary>Gets the attached <see cref="KernelModuleDatabase"/>, if loaded.</summary>
    public KernelModuleDatabase? ModuleDatabase => _moduleLoader.Database;

    /// <summary>
    /// Subscribes to <c>NETLINK_KOBJECT_UEVENT</c> BEFORE scanning sysfs, loads the kernel module database,
    /// runs any optional explicit boot module list, executes multi-wave <c>MODALIAS</c> coldplug convergence,
    /// and applies least-privilege <c>/dev</c> rights and symlinks to all discovered device nodes.
    /// </summary>
    public DeviceManagerReport InitializeAndColdplug(
        string? modulesRootDirectory = null,
        string? bootModulesListPath = ModuleLoader.DefaultBootModulesListPath,
        string sysfsRoot = "/sys",
        string devRoot = "/dev",
        TimeSpan? waveSettleDelay = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _sysfsRoot = sysfsRoot;
        _devRoot = devRoot;

        var pass = new ColdplugPass();

        // 1. Load /lib/modules/<release>/ metadata (modules.dep, modules.alias, modules.softdep, modules.builtin).
        if (AttachModuleDatabase(modulesRootDirectory) is { } warning) pass.Warnings.Add(warning);

        // 2. Subscribe to NETLINK_KOBJECT_UEVENT BEFORE coldplug so no hotplug/bus-probe events are missed.
        bool subscribed = false;
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            LinuxResult subRes = _ueventMonitor.Subscribe();
            subscribed = subRes.IsSuccess;
            if (!subscribed)
            {
                pass.Warnings.Add($"Failed to subscribe to NETLINK_KOBJECT_UEVENT: {subRes.Error}");
            }
        }

        // 3. Ensure baseline /dev symlinks (fd, stdin/stdout/stderr) and core pseudo-device permissions.
        _policyApplier.EnsureBaseDevEnvironment(devRoot);

        // 4. Load any explicit early boot list (e.g. non-modalias modules if specified).
        if (!string.IsNullOrWhiteSpace(bootModulesListPath) && File.Exists(bootModulesListPath))
        {
            ModuleLoadReport bootReport = _moduleLoader.LoadFromBootList(bootModulesListPath);
            pass.CountModules(bootReport);
        }

        // 5. Multi-wave coldplug convergence:
        //    Wave 1 discovers parent bus devices (e.g. PCI virtio_pci, xhci_pci, ahci) -> loads their drivers ->
        //    new child devices appear in /sys/devices & Netlink (e.g. virtio_blk, virtio_gpu, virtio_input, usb-hid) ->
        //    subsequent waves load child drivers and configure every resulting /dev node & symlink.
        TimeSpan settle = waveSettleDelay ?? (LinuxRuntimeInfo.IsSupportedLinuxTarget ? TimeSpan.FromMilliseconds(75) : TimeSpan.Zero);
        return RunColdplugWaves(pass, settle, subscribed);
    }

    /// <summary>
    /// Takes over the devices that are already there from another process: applies the rights and symlinks of their nodes, and
    /// removes the symlinks to devices that went away meanwhile. It loads no driver before <see cref="ReloadModulesAndColdplug"/>,
    /// and leaves the base of <c>/dev</c> to PID 1. The <see cref="UeventMonitor"/> has its socket already.
    /// </summary>
    internal void TakeOver(string sysfsRoot, string devRoot)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _sysfsRoot = sysfsRoot;
        _devRoot = devRoot;
        lock (_hotplugLock)
        {
            ApplySysfsState(new ColdplugPass());
            _policyApplier.RemoveOtherSymlinks(devRoot);
        }
    }

    /// <summary>
    /// Loads the drivers of all devices from the modules of the system image, in several passes over <c>/sys</c>. The image has more modules than the initramfs, and their <c>/lib/firmware</c>.
    /// So a driver that needs firmware, such as <c>amdgpu</c>, <c>i915</c>, <c>xe</c> or <c>nouveau</c>, only loads when it is there.
    /// </summary>
    /// <param name="modulesRootDirectory">Optional explicit modules directory; defaults to <c>/lib/modules/&lt;release&gt;</c>.</param>
    /// <param name="waveSettleDelay">Optional settle delay between coldplug waves (defaults to 150 ms on Linux).</param>
    /// <returns>Summary report for the post-reload coldplug pass.</returns>
    public DeviceManagerReport ReloadModulesAndColdplug(
        string? modulesRootDirectory = null,
        TimeSpan? waveSettleDelay = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var pass = new ColdplugPass();

        string? resolvedModulesDir = modulesRootDirectory ?? ResolveCurrentKernelModulesDirectory();
        if (!string.IsNullOrWhiteSpace(resolvedModulesDir))
        {
            KernelModuleDatabase? db = KernelModuleDatabase.TryLoadFromDirectory(resolvedModulesDir);
            if (db is not null)
            {
                _moduleLoader.AttachDatabase(db);
                Log.Info($"Reloaded module database '{resolvedModulesDir}' ({db.Entries.Count} module(s), {db.Aliases.Count} alias(es), {db.SoftDeps.Count} softdep(s), {db.Builtins.Count} builtin(s)).");
            }
            else
            {
                pass.Warnings.Add($"Kernel module database not found under '{resolvedModulesDir}'.");
            }
        }

        TimeSpan settle = waveSettleDelay ?? (LinuxRuntimeInfo.IsSupportedLinuxTarget ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero);
        return RunColdplugWaves(pass, settle, _ueventMonitor.IsSubscribed);
    }

    private DeviceManagerReport RunColdplugWaves(ColdplugPass pass, TimeSpan settle, bool subscribed)
    {
        lock (_hotplugLock)
        {
            _coldplug = pass;
            try
            {
                int waves = 0;
                while (waves < MaxColdplugWaves)
                {
                    waves++;
                    int before = pass.ModulesLoaded;
                    ApplySysfsState(pass);
                    int drained = PollHotplugEvents();
                    if (pass.ModulesLoaded == before && drained == 0) break;

                    if (settle > TimeSpan.Zero && waves < MaxColdplugWaves)
                    {
                        Thread.Sleep(settle);
                        PollHotplugEvents();
                    }
                }

                if (_moduleLoader.UsedUserspaceDecompressionFallback)
                {
                    pass.Warnings.Add("Running kernel lacks CONFIG_MODULE_DECOMPRESS; loaded .ko.gz modules via in-memory memfd decompression fallback.");
                }

                return new DeviceManagerReport(waves, pass.Aliases.Count, pass.ModulesLoaded, pass.ModulesFailed,
                    pass.ConfiguredNames.Count, pass.SymlinksEnsured, subscribed, pass.Warnings);
            }
            finally
            {
                _coldplug = null;
            }
        }
    }

    /// <summary>
    /// Reads sysfs once and makes the rest agree with it: updates the inventory, loads the modules of the aliases the pass
    /// has not tried, and applies the rights and symlinks of every <c>/dev</c> node. Called with <see cref="_hotplugLock"/>
    /// held. It never drains events, those it causes stay queued.
    /// </summary>
    private void ApplySysfsState(ColdplugPass pass, LinuxError? loss = null)
    {
        var aliases = new List<string>();
        var devices = new List<DeviceNodeInfo>();
        SysfsDeviceScanner.Scan(_sysfsRoot, aliases, devices);
        DeviceInventoryChanges changes = _ueventMonitor.ApplyColdplugSnapshot(devices, _sysfsRoot);
        int before = pass.ModulesLoaded;
        foreach (string alias in aliases)
        {
            if (pass.Aliases.Add(alias)) pass.CountModules(_moduleLoader.LoadModalias(alias));
        }

        // Reapply even unchanged nodes: devtmpfs may have recreated one with the same name and number.
        var configured = new HashSet<string>(StringComparer.Ordinal);
        foreach (DeviceNodeInfo node in _ueventMonitor.GetDevices())
        {
            if (node.DevName is not { } name || !configured.Add(name)) continue;
            if (ApplyNodePolicy(node) is { } links && pass.ConfiguredNames.Add(name))
            {
                pass.SymlinksEnsured += links;
            }
        }

        if (loss is { } cause)
        {
            Log.Warn($"Hotplug events were lost ({cause}). Read the devices again from sysfs: {changes.Added} added, {changes.Changed} changed, {changes.Removed} removed, {pass.ModulesLoaded - before} module(s) loaded, {configured.Count} /dev node(s) configured.");
        }
    }

    /// <summary>
    /// Brings the device state back in line with sysfs after the kernel dropped events. Raised by a poll, after its drain.
    /// </summary>
    private void ReconcileAfterLoss(LinuxError cause)
    {
        ColdplugPass pass = _coldplug ?? new ColdplugPass();
        ApplySysfsState(pass, cause);
        if (_coldplug is null)
        {
            foreach (string warning in pass.Warnings) Log.Warn(warning);
        }
    }

    private int? ApplyNodePolicy(DeviceNodeInfo node)
    {
        if (_policyApplier.ApplyDevice(node, _sysfsRoot, _devRoot) is not { } applied) return null;
        // In the sandbox of a service, some nodes such as /dev/null are read-only mounts. PID 1 has set their rights.
        if (applied.AttributeResult.IsError && applied.AttributeResult.Error != LinuxError.NoSuchFileOrDirectory && applied.AttributeResult.Error != LinuxError.ReadOnlyFileSystem)
        {
            Log.Warn($"Failed to apply /dev policy to '/dev/{node.DevName}': {applied.AttributeResult.Error}");
        }

        return applied.SymlinksEnsured;
    }

    /// <summary>
    /// Drains a bounded batch of kernel hotplug uevents from <c>NETLINK_KOBJECT_UEVENT</c>, automatically loading
    /// matching drivers for any <c>MODALIAS</c>, applying <c>/dev</c> permissions/symlinks for added nodes,
    /// and cleaning up symlinks for removed devices. After a loss, reconciles from sysfs at most once per second.
    /// </summary>
    /// <returns>The number of kernel messages that updated the inventory.</returns>
    public int PollHotplugEvents()
    {
        lock (_hotplugLock)
        {
            return _disposed == 0 ? _ueventMonitor.PollPendingEvents() : 0;
        }
    }

    /// <summary>
    /// Processes a single parsed <see cref="UeventMessage"/> under the same lock as hotplug polling.
    /// </summary>
    public bool ProcessHotplugMessage(UeventMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_hotplugLock)
        {
            return _ueventMonitor.ProcessUevent(message);
        }
    }

    private void HandleDeviceChanged(DeviceChangeEvent change)
    {
        if (change.Kind != DeviceChangeKind.Removed)
        {
            return;
        }

        int removed = _policyApplier.RemoveDeviceSymlinks(change.Device.DevPath);
        if (removed > 0)
        {
            Log.Info($"Hot-unplug '{change.Device.DevPath}' ({change.Device.Subsystem}): removed {removed} /dev symlink(s).");
        }
    }

    private void HandleLiveUevent(UeventMessage message)
    {
        string? action = message.Action;
        if (!string.Equals(action, "add", StringComparison.Ordinal) &&
            !string.Equals(action, "change", StringComparison.Ordinal) &&
            !string.Equals(action, "bind", StringComparison.Ordinal))
        {
            return;
        }

        // 1. Plug-and-play module autoloading via MODALIAS!
        if (!string.IsNullOrWhiteSpace(message.Modalias) && _moduleLoader.Database is not null)
        {
            ModuleLoadReport report = _moduleLoader.LoadModalias(message.Modalias);
            _coldplug?.CountModules(report);
            foreach (ModuleLoadItemResult item in report.Items)
            {
                if (item.Loaded && !item.AlreadyLoaded)
                {
                    Log.Info($"Hotplug autoloaded '{Path.GetFileName(item.ModulePath)}' for modalias '{message.Modalias}'.");
                }
                else if (!item.Loaded && _coldplug is null)
                {
                    Log.Warn($"Hotplug failed to load '{item.ModulePath}' for modalias '{message.Modalias}': {item.Error}");
                }
            }
        }

        // 2. Apply /dev permissions, ownership, and symlinks for any DEVNAME!
        if (!string.IsNullOrWhiteSpace(message.DevName))
        {
            var node = new DeviceNodeInfo(
                message.DevPath ?? string.Empty,
                message.Subsystem ?? string.Empty,
                message.DevName,
                message.Major,
                message.Minor,
                message.SeqNum ?? 0,
                message.Modalias);

            _ = ApplyNodePolicy(node);
        }
    }

    /// <summary>
    /// Loads drivers by name, with the modules that they need. The kernel gives them their devices, now and when one is plugged in. This looks
    /// at no device, handles no event and changes nothing in <c>/dev</c>.
    /// </summary>
    /// <param name="names">The names of the modules.</param>
    /// <param name="modulesRootDirectory">The directory with the modules, or <see langword="null"/> for that of the running kernel.</param>
    /// <returns>What was loaded or has failed. A driver that is not in the directory is missing in it.</returns>
    public ModuleLoadReport LoadDrivers(IEnumerable<string> names, string? modulesRootDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        _ = AttachModuleDatabase(modulesRootDirectory);
        return new ModuleLoadReport([.. names.SelectMany(name => _moduleLoader.LoadByNameOrAlias(name).Items)]);
    }

    // Returns what is wrong.
    private string? AttachModuleDatabase(string? directory)
    {
        if (_moduleLoader.Database is not null) return null;
        directory ??= ResolveCurrentKernelModulesDirectory();
        if (string.IsNullOrWhiteSpace(directory)) return null;
        if (KernelModuleDatabase.TryLoadFromDirectory(directory) is not { } database) return $"Kernel module database not found under '{directory}'.";
        _moduleLoader.AttachDatabase(database);
        Log.Info($"Loaded module database '{directory}' ({database.Entries.Count} module(s), {database.Aliases.Count} alias(es), {database.SoftDeps.Count} softdep(s), {database.Builtins.Count} builtin(s)).");
        return null;
    }

    private static string? ResolveCurrentKernelModulesDirectory()
    {
        KernelFeatures features = KernelFeatureProbe.Probe();
        if (!string.IsNullOrWhiteSpace(features.KernelRelease))
        {
            string candidate = $"/lib/modules/{features.KernelRelease}";
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        if (Directory.Exists("/lib/modules"))
        {
            string? first = Directory.EnumerateDirectories("/lib/modules").FirstOrDefault();
            if (!string.IsNullOrEmpty(first))
            {
                return first;
            }
        }

        return null;
    }

    /// <summary>What a coldplug, or the reconciliation after a loss, tried and did.</summary>
    private sealed class ColdplugPass
    {
        public readonly HashSet<string> Aliases = new(StringComparer.Ordinal);
        public readonly HashSet<string> ConfiguredNames = new(StringComparer.Ordinal);
        public readonly List<string> Warnings = [];
        public int ModulesLoaded;
        public int ModulesFailed;
        public int SymlinksEnsured;

        public void CountModules(ModuleLoadReport report)
        {
            foreach (ModuleLoadItemResult item in report.Items)
            {
                if (!item.Loaded)
                {
                    ModulesFailed++;
                    Warnings.Add($"Failed to load kernel module '{item.ModulePath}': {item.Error}");
                }
                else if (!item.AlreadyLoaded)
                {
                    ModulesLoaded++;
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_hotplugLock)
        {
            _ueventMonitor.UeventReceived -= HandleLiveUevent;
            _ueventMonitor.DeviceChanged -= HandleDeviceChanged;
            _ueventMonitor.EventsLost -= ReconcileAfterLoss;
            _ueventMonitor.Dispose();
        }
    }
}
