// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Summary report produced by <see cref="DeviceManager.InitializeAndColdplug"/>.
/// </summary>
/// <param name="ColdplugWaves">Number of multi-wave sysfs coldplug convergence passes executed.</param>
/// <param name="ModaliasScanned">Distinct <c>MODALIAS</c> identifiers discovered during coldplug.</param>
/// <param name="ModulesLoaded">Total number of kernel modules newly loaded (excluding already-loaded/built-in).</param>
/// <param name="ModulesFailed">Total number of module load failures.</param>
/// <param name="NodesConfigured">Total number of <c>/dev</c> device nodes configured with least-privilege permissions.</param>
/// <param name="SymlinksEnsured">Total number of <c>/dev</c> symlinks ensured (<c>virtio-ports/*</c>, <c>char/*</c>, <c>block/*</c>).</param>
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
    private const int MaxSysfsScanDepth = 16;

    private readonly UeventMonitor _ueventMonitor;
    private readonly ModuleLoader _moduleLoader;
    private readonly DeviceNodePolicyApplier _policyApplier;
    private readonly BoundedRingLogger? _logger;
    private readonly HashSet<string> _attemptedModaliases = new(StringComparer.Ordinal);
    private readonly object _stateLock = new();

    private string _sysfsRoot = "/sys";
    private string _devRoot = "/dev";
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="DeviceManager"/>.
    /// </summary>
    public DeviceManager(
        ModuleLoader? moduleLoader = null,
        DeviceNodePolicyApplier? policyApplier = null,
        UeventMonitor? ueventMonitor = null,
        BoundedRingLogger? logger = null)
    {
        _moduleLoader = moduleLoader ?? new ModuleLoader();
        _policyApplier = policyApplier ?? new DeviceNodePolicyApplier();
        _ueventMonitor = ueventMonitor ?? new UeventMonitor();
        _logger = logger;
        _ueventMonitor.UeventReceived += HandleLiveUevent;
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

        var warnings = new List<string>();
        int modulesLoaded = 0;
        int modulesFailed = 0;
        int nodesConfigured = 0;
        int symlinksEnsured = 0;

        // 1. Load /lib/modules/<release>/ metadata (modules.dep, modules.alias, modules.softdep, modules.builtin).
        if (_moduleLoader.Database is null)
        {
            string? resolvedModulesDir = modulesRootDirectory ?? ResolveCurrentKernelModulesDirectory();
            if (!string.IsNullOrWhiteSpace(resolvedModulesDir))
            {
                KernelModuleDatabase? db = KernelModuleDatabase.TryLoadFromDirectory(resolvedModulesDir);
                if (db is not null)
                {
                    _moduleLoader.AttachDatabase(db);
                    _logger?.Info("devices", $"Loaded module database '{resolvedModulesDir}' ({db.Entries.Count} module(s), {db.Aliases.Count} alias(es), {db.SoftDeps.Count} softdep(s), {db.Builtins.Count} builtin(s)).");
                }
                else
                {
                    warnings.Add($"Kernel module database not found under '{resolvedModulesDir}'.");
                }
            }
        }

        // 2. Subscribe to NETLINK_KOBJECT_UEVENT BEFORE coldplug so no hotplug/bus-probe events are missed.
        bool subscribed = false;
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            LinuxResult subRes = _ueventMonitor.Subscribe();
            subscribed = subRes.IsSuccess;
            if (!subscribed)
            {
                warnings.Add($"Failed to subscribe to NETLINK_KOBJECT_UEVENT: {subRes.Error}");
            }
        }

        // 3. Ensure baseline /dev symlinks (fd, stdin/stdout/stderr) and core pseudo-device permissions.
        _policyApplier.EnsureBaseDevEnvironment(devRoot);

        // 4. Load any explicit early boot list (e.g. non-modalias modules if specified).
        if (!string.IsNullOrWhiteSpace(bootModulesListPath) && File.Exists(bootModulesListPath))
        {
            ModuleLoadReport bootReport = _moduleLoader.LoadFromBootList(bootModulesListPath);
            CountModuleLoadResults(bootReport, ref modulesLoaded, ref modulesFailed, warnings);
        }

        // 5. Multi-wave coldplug convergence:
        //    Wave 1 discovers parent bus devices (e.g. PCI virtio_pci, xhci_pci, ahci) -> loads their drivers ->
        //    new child devices appear in /sys/devices & Netlink (e.g. virtio_blk, virtio_gpu, virtio_input, usb-hid) ->
        //    subsequent waves load child drivers and configure every resulting /dev node & symlink.
        TimeSpan settle = waveSettleDelay ?? (LinuxRuntimeInfo.IsSupportedLinuxTarget ? TimeSpan.FromMilliseconds(75) : TimeSpan.Zero);
        int wavesExecuted = RunColdplugWaves(
            sysfsRoot,
            devRoot,
            settle,
            ref modulesLoaded,
            ref modulesFailed,
            ref nodesConfigured,
            ref symlinksEnsured,
            warnings);

        if (_moduleLoader.UsedUserspaceDecompressionFallback)
        {
            warnings.Add("Running kernel lacks CONFIG_MODULE_DECOMPRESS; loaded .ko.gz modules via in-memory memfd decompression fallback.");
        }

        int totalModaliases;
        lock (_stateLock)
        {
            totalModaliases = _attemptedModaliases.Count;
        }

        return new DeviceManagerReport(
            ColdplugWaves: wavesExecuted,
            ModaliasScanned: totalModaliases,
            ModulesLoaded: modulesLoaded,
            ModulesFailed: modulesFailed,
            NodesConfigured: nodesConfigured,
            SymlinksEnsured: symlinksEnsured,
            UeventSubscribed: subscribed,
            Warnings: warnings);
    }

    /// <summary>
    /// Reloads the <see cref="KernelModuleDatabase"/> after the OS image, which can hold more
    /// modules than the initramfs and their <c>/lib/firmware</c>, became the root, and runs a fresh multi-wave sysfs coldplug pass so
    /// firmware-dependent drivers (such as bare-metal GPU modules <c>amdgpu</c>, <c>i915</c>, <c>xe</c>, and
    /// <c>nouveau</c>) load only once firmware microcode is available.
    /// </summary>
    /// <param name="modulesRootDirectory">Optional explicit modules directory; defaults to <c>/lib/modules/&lt;release&gt;</c>.</param>
    /// <param name="waveSettleDelay">Optional settle delay between coldplug waves (defaults to 150 ms on Linux).</param>
    /// <returns>Summary report for the post-reload coldplug pass.</returns>
    public DeviceManagerReport ReloadModulesAndColdplug(
        string? modulesRootDirectory = null,
        TimeSpan? waveSettleDelay = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var warnings = new List<string>();
        int modulesLoaded = 0;
        int modulesFailed = 0;
        int nodesConfigured = 0;
        int symlinksEnsured = 0;

        string? resolvedModulesDir = modulesRootDirectory ?? ResolveCurrentKernelModulesDirectory();
        if (!string.IsNullOrWhiteSpace(resolvedModulesDir))
        {
            KernelModuleDatabase? db = KernelModuleDatabase.TryLoadFromDirectory(resolvedModulesDir);
            if (db is not null)
            {
                _moduleLoader.AttachDatabase(db);
                _logger?.Info("devices", $"Reloaded module database '{resolvedModulesDir}' ({db.Entries.Count} module(s), {db.Aliases.Count} alias(es), {db.SoftDeps.Count} softdep(s), {db.Builtins.Count} builtin(s)).");
            }
            else
            {
                warnings.Add($"Kernel module database not found under '{resolvedModulesDir}'.");
            }
        }

        lock (_stateLock)
        {
            _attemptedModaliases.Clear();
        }

        TimeSpan settle = waveSettleDelay ?? (LinuxRuntimeInfo.IsSupportedLinuxTarget ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero);
        int wavesExecuted = RunColdplugWaves(
            _sysfsRoot,
            _devRoot,
            settle,
            ref modulesLoaded,
            ref modulesFailed,
            ref nodesConfigured,
            ref symlinksEnsured,
            warnings);

        int totalModaliases;
        lock (_stateLock)
        {
            totalModaliases = _attemptedModaliases.Count;
        }

        return new DeviceManagerReport(
            ColdplugWaves: wavesExecuted,
            ModaliasScanned: totalModaliases,
            ModulesLoaded: modulesLoaded,
            ModulesFailed: modulesFailed,
            NodesConfigured: nodesConfigured,
            SymlinksEnsured: symlinksEnsured,
            UeventSubscribed: _ueventMonitor.IsSubscribed,
            Warnings: warnings);
    }

    private int RunColdplugWaves(
        string sysfsRoot,
        string devRoot,
        TimeSpan settle,
        ref int modulesLoaded,
        ref int modulesFailed,
        ref int nodesConfigured,
        ref int symlinksEnsured,
        List<string> warnings)
    {
        var configuredDevNames = new HashSet<string>(StringComparer.Ordinal);
        int wavesExecuted = 0;

        for (int wave = 1; wave <= MaxColdplugWaves; wave++)
        {
            wavesExecuted = wave;
            int waveLoaded = 0;

            // Scan sysfs for MODALIAS entries and device uevents.
            var discoveredModaliases = new List<string>();
            var discoveredNodes = new List<DeviceNodeInfo>();
            ScanSysfsDevices(sysfsRoot, discoveredModaliases, discoveredNodes);

            foreach (string modalias in discoveredModaliases)
            {
                bool isNew;
                lock (_stateLock)
                {
                    isNew = _attemptedModaliases.Add(modalias);
                }

                if (!isNew)
                {
                    continue;
                }

                ModuleLoadReport loadReport = _moduleLoader.LoadModalias(modalias);
                int before = modulesLoaded;
                CountModuleLoadResults(loadReport, ref modulesLoaded, ref modulesFailed, warnings);
                waveLoaded += modulesLoaded - before;
            }

            // Reconcile coldplug nodes into UeventMonitor and apply /dev rights + symlinks.
            _ueventMonitor.ApplyColdplugSnapshot(discoveredNodes);
            foreach (DeviceNodeInfo node in discoveredNodes)
            {
                if (string.IsNullOrEmpty(node.DevName) || !configuredDevNames.Add(node.DevName))
                {
                    continue;
                }

                var applied = _policyApplier.ApplyDevice(node, sysfsRoot, devRoot);
                if (applied is { } result)
                {
                    nodesConfigured++;
                    symlinksEnsured += result.SymlinksEnsured;
                }
            }

            // Drain any Netlink uevents triggered by drivers loaded in this wave.
            int drained = PollHotplugEvents();

            if (waveLoaded == 0 && drained == 0)
            {
                break;
            }

            if (settle > TimeSpan.Zero && wave < MaxColdplugWaves)
            {
                Thread.Sleep(settle);
                // Drain events that arrived during the brief settle window.
                _ = PollHotplugEvents();
            }
        }

        return wavesExecuted;
    }

    /// <summary>
    /// Ensures the kernel filesystem driver for <paramref name="fileSystemType"/> (for example <c>ext4</c> or <c>vfat</c>)
    /// and its <c>softdep</c> prerequisites (for example <c>crc32c</c>) are loaded before mounting.
    /// </summary>
    public ModuleLoadReport EnsureFileSystemModuleLoaded(string fileSystemType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileSystemType);
        if (_moduleLoader.Database is null)
        {
            return new ModuleLoadReport([]);
        }

        ModuleLoadReport report = _moduleLoader.LoadByNameOrAlias("fs-" + fileSystemType);
        if (report.Items.Count == 0)
        {
            report = _moduleLoader.LoadByNameOrAlias(fileSystemType);
        }

        return report;
    }

    /// <summary>
    /// Drains all pending kernel hotplug uevents from <c>NETLINK_KOBJECT_UEVENT</c>, automatically loading
    /// matching drivers for any <c>MODALIAS</c>, applying <c>/dev</c> permissions/symlinks for added nodes,
    /// and cleaning up symlinks for removed devices.
    /// </summary>
    /// <returns>The number of kernel uevents processed.</returns>
    public int PollHotplugEvents()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        return _ueventMonitor.PollPendingEvents();
    }

    /// <summary>
    /// Processes a single parsed <see cref="UeventMessage"/> directly (used by <see cref="UeventMonitor"/> and unit tests).
    /// </summary>
    public bool ProcessHotplugMessage(UeventMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return _ueventMonitor.ProcessUevent(message);
    }

    private void HandleLiveUevent(UeventMessage message)
    {
        string? action = message.Action;
        if (string.IsNullOrEmpty(action))
        {
            return;
        }

        if (string.Equals(action, "remove", StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(message.DevPath))
            {
                int removed = _policyApplier.RemoveDeviceSymlinks(message.DevPath);
                if (removed > 0)
                {
                    _logger?.Info("devices", $"Hot-unplug '{message.DevPath}' ({message.Subsystem}): removed {removed} /dev symlink(s).");
                }
            }

            return;
        }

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
            foreach (ModuleLoadItemResult item in report.Items)
            {
                if (item.Loaded && !item.AlreadyLoaded)
                {
                    _logger?.Info("devices", $"Hotplug autoloaded '{Path.GetFileName(item.ModulePath)}' for modalias '{message.Modalias}'.");
                }
                else if (!item.Loaded)
                {
                    _logger?.Warn("devices", $"Hotplug failed to load '{item.ModulePath}' for modalias '{message.Modalias}': {item.Error}");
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

            var applied = _policyApplier.ApplyDevice(node, _sysfsRoot, _devRoot);
            if (applied is { } result && result.AttributeResult.IsError && result.AttributeResult.Error != LinuxError.NoSuchFileOrDirectory)
            {
                _logger?.Warn("devices", $"Failed to apply /dev policy to '/dev/{message.DevName}': {result.AttributeResult.Error}");
            }
        }
    }

    private static void ScanSysfsDevices(
        string sysfsRoot,
        List<string> modaliases,
        List<DeviceNodeInfo> deviceNodes)
    {
        bool scannedFlatSysfs = false;

        // Fast flat scan of /sys/bus/*/devices/* — Linux exposes every hardware bus device with a MODALIAS
        // directly here (PCI, virtio, USB, HID, ACPI, platform, serio, SCSI, NVMe, PNP, etc.), avoiding
        // slow recursive traversal of thousands of attribute directories under /sys/devices.
        string busRoot = Path.Combine(sysfsRoot, "bus");
        if (Directory.Exists(busRoot))
        {
            scannedFlatSysfs = true;
            try
            {
                foreach (string busDir in Directory.EnumerateDirectories(busRoot))
                {
                    string busName = Path.GetFileName(busDir);
                    string devicesSubDir = Path.Combine(busDir, "devices");
                    if (!Directory.Exists(devicesSubDir))
                    {
                        continue;
                    }

                    foreach (string entryDir in Directory.EnumerateDirectories(devicesSubDir))
                    {
                        TryReadSysfsNode(entryDir, sysfsRoot, busName, modaliases, deviceNodes);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Fast flat scan of /sys/class/*/* — Linux exposes every character/block/DRM/input/tty/virtio-ports
        // device node directly here.
        string classRoot = Path.Combine(sysfsRoot, "class");
        if (Directory.Exists(classRoot))
        {
            try
            {
                foreach (string subsystemDir in Directory.EnumerateDirectories(classRoot))
                {
                    string subsystem = Path.GetFileName(subsystemDir);
                    foreach (string entryDir in Directory.EnumerateDirectories(subsystemDir))
                    {
                        TryReadSysfsNode(entryDir, sysfsRoot, subsystem, modaliases, deviceNodes);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Also scan /sys/block/* for block devices and their partition subdirectories (e.g. vda/vda1).
        string blockRoot = Path.Combine(sysfsRoot, "block");
        if (Directory.Exists(blockRoot))
        {
            try
            {
                foreach (string blockDir in Directory.EnumerateDirectories(blockRoot))
                {
                    TryReadSysfsNode(blockDir, sysfsRoot, "block", modaliases, deviceNodes);
                    foreach (string childDir in Directory.EnumerateDirectories(blockDir))
                    {
                        if (File.Exists(Path.Combine(childDir, "partition")))
                        {
                            TryReadSysfsNode(childDir, sysfsRoot, "block", modaliases, deviceNodes);
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Fallback to bounded recursive /sys/devices scan only when /sys/bus is absent (e.g. minimal/synthetic sysfs).
        if (!scannedFlatSysfs)
        {
            string devicesDir = Path.Combine(sysfsRoot, "devices");
            if (Directory.Exists(devicesDir))
            {
                ScanDirectoryRecursive(devicesDir, sysfsRoot, depth: 0, modaliases, deviceNodes);
            }
        }
    }

    private static void ScanDirectoryRecursive(
        string directory,
        string sysfsRoot,
        int depth,
        List<string> modaliases,
        List<DeviceNodeInfo> deviceNodes)
    {
        if (depth > MaxSysfsScanDepth)
        {
            return;
        }

        TryReadSysfsNode(directory, sysfsRoot, fallbackSubsystem: null, modaliases, deviceNodes);

        try
        {
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                // Do NOT descend into symlinks under /sys/devices (e.g. subsystem, driver, firmware_node) to prevent loops!
                var info = new DirectoryInfo(child);
                if (info.LinkTarget is not null)
                {
                    continue;
                }

                ScanDirectoryRecursive(child, sysfsRoot, depth + 1, modaliases, deviceNodes);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryReadSysfsNode(
        string dirPath,
        string sysfsRoot,
        string? fallbackSubsystem,
        List<string> modaliases,
        List<DeviceNodeInfo> deviceNodes)
    {
        string? modalias = null;
        string modaliasFile = Path.Combine(dirPath, "modalias");
        if (File.Exists(modaliasFile))
        {
            try
            {
                string raw = File.ReadAllText(modaliasFile, Encoding.UTF8).Trim();
                if (raw.Length > 0)
                {
                    modalias = raw;
                    modaliases.Add(raw);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        string ueventFile = Path.Combine(dirPath, "uevent");
        if (!File.Exists(ueventFile))
        {
            return;
        }

        try
        {
            string? devName = null;
            string? subsystem = fallbackSubsystem;
            string? ueventModalias = null;
            int? major = null;
            int? minor = null;

            foreach (string line in File.ReadLines(ueventFile))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string k = line[..eq];
                string v = line[(eq + 1)..];
                switch (k)
                {
                    case "DEVNAME":
                        devName = v;
                        break;
                    case "SUBSYSTEM":
                        subsystem = v;
                        break;
                    case "MODALIAS":
                        ueventModalias = v;
                        break;
                    case "MAJOR":
                        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int maj))
                        {
                            major = maj;
                        }

                        break;
                    case "MINOR":
                        if (int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out int min))
                        {
                            minor = min;
                        }

                        break;
                }
            }

            if (!string.IsNullOrWhiteSpace(ueventModalias) && !string.Equals(ueventModalias, modalias, StringComparison.Ordinal))
            {
                modalias = ueventModalias;
                modaliases.Add(ueventModalias);
            }

            if (string.IsNullOrEmpty(subsystem))
            {
                string subLink = Path.Combine(dirPath, "subsystem");
                if (Directory.Exists(subLink))
                {
                    string? target = new DirectoryInfo(subLink).ResolveLinkTarget(returnFinalTarget: true)?.Name;
                    if (!string.IsNullOrEmpty(target))
                    {
                        subsystem = target;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(devName))
            {
                string resolved = new DirectoryInfo(dirPath).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dirPath;
                string relative = Path.GetRelativePath(Path.GetFullPath(sysfsRoot), resolved).Replace('\\', '/');
                if (!relative.StartsWith("../", StringComparison.Ordinal) && relative != "..")
                {
                    deviceNodes.Add(new DeviceNodeInfo(
                        "/" + relative,
                        subsystem ?? string.Empty,
                        devName,
                        major,
                        minor,
                        LastSeqNum: 0,
                        Modalias: modalias));
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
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

    private void CountModuleLoadResults(
        ModuleLoadReport report,
        ref int loadedCount,
        ref int failedCount,
        List<string> warnings)
    {
        foreach (ModuleLoadItemResult item in report.Items)
        {
            if (item.Loaded)
            {
                if (!item.AlreadyLoaded)
                {
                    loadedCount++;
                }
            }
            else
            {
                failedCount++;
                warnings.Add($"Failed to load kernel module '{item.ModulePath}': {item.Error}");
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

        _ueventMonitor.UeventReceived -= HandleLiveUevent;
        _ueventMonitor.Dispose();
    }
}
