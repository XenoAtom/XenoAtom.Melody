// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;

namespace XenoAtom.Melody.Builder.Kernel;

/// <summary>
/// Declarative initramfs hardware/filesystem feature profile modeled after Alpine Linux <c>mkinitfs</c>
/// (<c>features.d/*.modules</c>).
/// </summary>
/// <param name="Name">Short feature identifier (for example <c>virtio</c>, <c>usb</c>, <c>hid</c>, <c>ext4</c>).</param>
/// <param name="Description">Human-readable summary of hardware or filesystem support enabled by this feature.</param>
/// <param name="ModulePatterns">Relative glob patterns beneath <c>/lib/modules/&lt;release&gt;/</c> (without extension).</param>
public sealed record InitramfsFeatureDefinition(
    string Name,
    string Description,
    IReadOnlyList<string> ModulePatterns);

/// <summary>
/// Built-in <c>mkinitfs</c>-style catalog of kernel module feature sets for Melody OS initramfs images.
/// Feature patterns are resolved against the pinned kernel's <c>modules.dep</c>, <c>modules.alias</c>,
/// <c>modules.softdep</c>, and <c>modules.builtin</c> without decompressing module payloads.
/// </summary>
public static class InitramfsFeatureCatalog
{
    private static readonly Dictionary<string, InitramfsFeatureDefinition> FeaturesByName;

    /// <summary>
    /// Default modern feature set of a Melody OS image (virtio, NVMe, SATA/AHCI, SCSI, USB, HID/evdev input, DRM/KMS,
    /// networking, ext4, vfat, and base crypto/RTC/RNG). Its initramfs only holds those of <see cref="InitramfsFeatures"/>.
    /// </summary>
    public static IReadOnlyList<string> DefaultFeatures { get; } =
    [
        "base",
        "watchdog",
        "virtio",
        "virtio-devices",
        "nvme",
        "ata",
        "scsi",
        "usb",
        "console",
        "hid",
        "drm",
        "network",
        "erofs",
        "ext4",
        "vfat",
    ];

    /// <summary>
    /// What an image for a real machine has in addition to its other features. A virtual machine needs none of them.
    /// </summary>
    public static IReadOnlyList<string> HardwareFeatures { get; } =
    [
        "nvme-vmd",
        "drm-hw",
        "network-hw",
        "machine",
    ];

    /// <summary>
    /// The features that the initramfs of an image with a system image can hold: what finds and mounts the system image, the watchdog,
    /// which starts before that, and the console of PID 1 for the case that there is no system image. The drivers of all other features
    /// are only in the system image.
    /// </summary>
    public static IReadOnlyList<string> InitramfsFeatures { get; } =
    [
        "base",
        "watchdog",
        "virtio",
        "nvme",
        "nvme-vmd",
        "ata",
        "scsi",
        "usb",
        "console",
        "erofs",
        "ext4",
        "vfat",
    ];

    static InitramfsFeatureCatalog()
    {
        InitramfsFeatureDefinition[] defs =
        [
            new(
                "base",
                "Core checksum/CRC crypto, hardware RNG, RTC drivers, and the EFI variables with the log of a kernel panic",
                [
                    "kernel/crypto/crc32*",
                    "kernel/arch/*/crypto/crc32*",
                    "kernel/drivers/char/hw_random/*",
                    "kernel/drivers/rtc/*",
                    "kernel/drivers/firmware/efi/efi-pstore*",
                    "kernel/fs/efivarfs/*",
                ]),
            new(
                "watchdog",
                "Hardware watchdogs (Intel iTCO, AMD SP5100, ACPI WDAT, and the one of an Arm VM), and the drivers that create the device of the first one",
                [
                    "kernel/drivers/watchdog/iTCO_wdt*",
                    "kernel/drivers/watchdog/sp5100_tco*",
                    "kernel/drivers/watchdog/wdat_wdt*",
                    "kernel/drivers/watchdog/i6300esb*",
                    "kernel/drivers/mfd/lpc_ich*",
                    "kernel/drivers/i2c/busses/i2c-i801*",
                ]),
            new(
                "virtio",
                "Virtio PCI/MMIO transport, block, SCSI, console, and RNG, and the files that QEMU passes on, such as the pairing with a PC",
                [
                    "kernel/drivers/virtio/virtio",
                    "kernel/drivers/virtio/virtio_ring*",
                    "kernel/drivers/virtio/virtio_pci*",
                    "kernel/drivers/virtio/virtio_mmio*",
                    "kernel/drivers/block/virtio_blk*",
                    "kernel/drivers/scsi/virtio_scsi*",
                    "kernel/drivers/char/virtio_console*",
                    "kernel/drivers/char/hw_random/virtio-rng*",
                    "kernel/drivers/firmware/qemu_fw_cfg*",
                ]),
            new(
                "virtio-devices",
                "The other virtio devices: GPU, input, network, memory balloon, and virtiofs",
                [
                    "kernel/drivers/virtio/*",
                    "kernel/drivers/gpu/drm/virtio/*",
                    "kernel/drivers/net/virtio_net*",
                    "kernel/fs/fuse/virtiofs*",
                ]),
            new(
                "nvme",
                "NVMe PCIe block storage host controllers",
                [
                    "kernel/drivers/nvme/host/*",
                ]),
            new(
                "nvme-vmd",
                "NVMe disks behind a controller of Intel (VMD), which many PCs switch on in their firmware",
                [
                    "kernel/drivers/pci/controller/vmd",
                ]),
            new(
                "ata",
                "AHCI / SATA / legacy IDE block storage controllers",
                [
                    "kernel/drivers/ata/ahci*",
                    "kernel/drivers/ata/libahci*",
                    "kernel/drivers/ata/ata_piix*",
                    "kernel/drivers/ata/ata_generic*",
                    "kernel/drivers/ata/pata_acpi*",
                ]),
            new(
                "scsi",
                "SCSI disk and optical block storage drivers",
                [
                    "kernel/drivers/scsi/sd_mod*",
                    "kernel/drivers/scsi/sr_mod*",
                    "kernel/drivers/scsi/virtio_scsi*",
                ]),
            new(
                "usb",
                "USB host controllers (xHCI/eHCI/oHCI/uHCI) and USB mass storage",
                [
                    "kernel/drivers/usb/common/*",
                    "kernel/drivers/usb/core/*",
                    "kernel/drivers/usb/host/xhci*",
                    "kernel/drivers/usb/host/ehci*",
                    "kernel/drivers/usb/host/ohci*",
                    "kernel/drivers/usb/host/uhci*",
                    "kernel/drivers/usb/storage/*",
                ]),
            new(
                "console",
                "USB keyboards, and the screen that the firmware has set up: for the console of PID 1",
                [
                    "kernel/drivers/hid/hid",
                    "kernel/drivers/hid/hid-generic",
                    "kernel/drivers/hid/usbhid/usbhid",
                    "kernel/drivers/gpu/drm/sysfb/simpledrm",
                ]),
            new(
                "hid",
                "USB/generic HID and evdev keyboard/mouse/touch input drivers, and the power button of the machine",
                [
                    "kernel/drivers/hid/hid*",
                    "kernel/drivers/hid/usbhid/*",
                    "kernel/drivers/input/evdev*",
                    "kernel/drivers/input/keyboard/*",
                    "kernel/drivers/input/mouse/*",
                    "kernel/drivers/acpi/button*",
                ]),
            new(
                "drm",
                "Portable and VM DRM/KMS display drivers (virtio-gpu, bochs, qxl, vkms)",
                [
                    "kernel/drivers/gpu/drm/virtio/*",
                    "kernel/drivers/gpu/drm/tiny/bochs*",
                    "kernel/drivers/gpu/drm/qxl/*",
                    "kernel/drivers/gpu/drm/vkms/*",
                ]),
            new(
                "drm-hw",
                "Bare-metal GPU DRM/KMS drivers (Intel i915/xe, AMD amdgpu, NVIDIA nouveau, ARM64 SoC GPUs)",
                [
                    "kernel/drivers/gpu/drm/i915/*",
                    "kernel/drivers/gpu/drm/xe/*",
                    "kernel/drivers/gpu/drm/amd/amdgpu/*",
                    "kernel/drivers/gpu/drm/nouveau/*",
                    "kernel/drivers/gpu/drm/panfrost/*",
                    "kernel/drivers/gpu/drm/panthor/*",
                    "kernel/drivers/gpu/drm/msm/*",
                    "kernel/drivers/gpu/drm/vc4/*",
                    "kernel/drivers/gpu/drm/v3d/*",
                    "kernel/drivers/gpu/drm/lima/*",
                    "kernel/drivers/gpu/drm/etnaviv/*",
                    "kernel/drivers/gpu/drm/rockchip/*",
                    "kernel/drivers/gpu/drm/meson/*",
                    "kernel/drivers/gpu/drm/tegra/*",
                ]),
            new(
                "network",
                "Common virtual and wired Ethernet NIC drivers",
                [
                    "kernel/drivers/net/virtio_net*",
                    "kernel/drivers/net/ethernet/intel/e1000/*",
                    "kernel/drivers/net/ethernet/intel/e1000e/*",
                ]),
            new(
                "network-hw",
                "Network cards of real machines, on the board and at USB. Those of Intel's e1000e are in the feature network",
                [
                    "kernel/drivers/net/ethernet/intel/igc/*",
                    "kernel/drivers/net/ethernet/intel/igb/*",
                    "kernel/drivers/net/ethernet/realtek/*",
                    "kernel/drivers/net/phy/realtek/*",
                    "kernel/drivers/net/ethernet/aquantia/atlantic/*",
                    "kernel/drivers/net/ethernet/broadcom/tg3",
                    "kernel/drivers/net/ethernet/atheros/alx/*",
                    "kernel/drivers/net/usb/r8152",
                    "kernel/drivers/net/usb/ax88179_178a",
                    "kernel/drivers/net/usb/cdc_ether",
                    "kernel/drivers/net/usb/cdc_ncm",
                ]),
            new(
                "machine",
                "The board of a real machine: temperature, fans, battery, and input devices at I2C and SMBus such as the touchpad of a laptop",
                [
                    "kernel/drivers/acpi/thermal",
                    "kernel/drivers/acpi/fan",
                    "kernel/drivers/acpi/battery",
                    "kernel/drivers/acpi/ac",
                    "kernel/drivers/thermal/intel/int340x_thermal/processor_thermal_device*",
                    "kernel/drivers/hid/i2c-hid/i2c-hid-acpi",

                    // psmouse gives many touchpads of Synaptics to this driver, and then no longer reads them itself, also when the driver does not exist.
                    "kernel/drivers/input/rmi4/rmi_smbus",
                    "kernel/drivers/pinctrl/intel/*",
                ]),
            new(
                "erofs",
                "EROFS read-only demand-paged OS rootfs filesystem driver",
                [
                    "kernel/fs/erofs/*",
                ]),
            new(
                "ext4",
                "ext4 persistent filesystem and journal drivers",
                [
                    "kernel/fs/ext4/*",
                    "kernel/fs/jbd2/*",
                    "kernel/fs/mbcache*",
                ]),
            new(
                "vfat",
                "FAT32 / VFAT EFI System Partition filesystem and NLS codepages",
                [
                    "kernel/fs/fat/*",
                    "kernel/fs/nls/nls_ascii*",
                    "kernel/fs/nls/nls_utf8*",
                    "kernel/fs/nls/nls_cp437*",
                    "kernel/fs/nls/nls_iso8859-1*",
                ]),
            new(
                "btrfs",
                "Btrfs copy-on-write filesystem driver",
                [
                    "kernel/fs/btrfs/*",
                ]),
            new(
                "xfs",
                "XFS filesystem driver",
                [
                    "kernel/fs/xfs/*",
                ]),
        ];

        FeaturesByName = new Dictionary<string, InitramfsFeatureDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in defs)
        {
            FeaturesByName[def.Name] = def;
        }
    }

    /// <summary>Gets all registered feature definitions.</summary>
    public static IReadOnlyCollection<InitramfsFeatureDefinition> All => FeaturesByName.Values;

    /// <summary>Looks up a feature definition by name (case-insensitive).</summary>
    public static bool TryGetFeature(string name, out InitramfsFeatureDefinition? definition)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            definition = null;
            return false;
        }

        return FeaturesByName.TryGetValue(name.Trim(), out definition);
    }

    /// <summary>
    /// Expands a list of feature names into their combined module path glob patterns.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown if an unknown feature name is requested.</exception>
    public static IReadOnlyList<string> ExpandFeaturePatterns(IEnumerable<string> featureNames)
    {
        ArgumentNullException.ThrowIfNull(featureNames);
        var patterns = new List<string>();
        var seenFeatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawName in featureNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var name = rawName.Trim();
            if (!seenFeatures.Add(name))
            {
                continue;
            }

            if (!FeaturesByName.TryGetValue(name, out var def))
            {
                throw new ArgumentException(
                    $"Unknown initramfs feature '{name}'. Available features: {string.Join(", ", FeaturesByName.Keys)}.",
                    nameof(featureNames));
            }

            patterns.AddRange(def.ModulePatterns);
        }

        return patterns;
    }

    /// <summary>
    /// Matches a relative module path (for example <c>kernel/drivers/virtio/virtio_pci.ko.gz</c>)
    /// against an <c>mkinitfs</c>-style glob pattern (for example <c>kernel/drivers/virtio/*</c>).
    /// A pattern ending in <c>/*</c> matches any module directly or nested beneath that directory.
    /// </summary>
    public static bool MatchesModulePattern(string pattern, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        // Normalize slashes and compare against both full path and extension-stripped path.
        var cleanPattern = pattern.Trim().TrimStart('/');
        var cleanPath = relativePath.Trim().TrimStart('/');

        if (WildcardMatch(cleanPattern.AsSpan(), cleanPath.AsSpan()))
        {
            return true;
        }

        // Strip .ko / .ko.gz / .ko.zst / .ko.xz suffix so "kernel/fs/ext4/ext4" matches ".../ext4.ko.gz".
        var stripped = StripModuleExtension(cleanPath);
        return WildcardMatch(cleanPattern.AsSpan(), stripped.AsSpan());
    }

    private static string StripModuleExtension(string path)
    {
        if (path.EndsWith(".ko.gz", StringComparison.OrdinalIgnoreCase)) return path[..^6];
        if (path.EndsWith(".ko.zst", StringComparison.OrdinalIgnoreCase)) return path[..^7];
        if (path.EndsWith(".ko.xz", StringComparison.OrdinalIgnoreCase)) return path[..^6];
        if (path.EndsWith(".ko", StringComparison.OrdinalIgnoreCase)) return path[..^3];
        return path;
    }

    private static bool WildcardMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int p = 0;
        int t = 0;
        int starP = -1;
        int starT = -1;

        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                while (p < pattern.Length && pattern[p] == '*')
                {
                    p++;
                }

                if (p == pattern.Length)
                {
                    return true;
                }

                starP = p;
                starT = t;
            }
            else if (starP >= 0)
            {
                starT++;
                t = starT;
                p = starP;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }
}
