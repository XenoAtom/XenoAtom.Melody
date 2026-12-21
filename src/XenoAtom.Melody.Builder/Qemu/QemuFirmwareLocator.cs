// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using XenoAtom.Melody.Builder.Disk;

namespace XenoAtom.Melody.Builder.Qemu;

/// <summary>
/// Resolved UEFI firmware image pair (read-only code flash + optional writable NVRAM template).
/// </summary>
/// <param name="CodePath">Full path to read-only OVMF/AAVMF code firmware image.</param>
/// <param name="VarsTemplatePath">Full path to blank NVRAM variables template image, if separate from <paramref name="CodePath"/>.</param>
public sealed record QemuUefiFirmware(string CodePath, string? VarsTemplatePath);

/// <summary>
/// Discovers OVMF (<c>x86_64</c>) and AAVMF (<c>aarch64</c>) UEFI firmware images bundled with QEMU
/// or installed in standard Windows, Linux, and macOS locations, and prepares clean per-VM NVRAM copies.
/// </summary>
public static class QemuFirmwareLocator
{
    private static readonly (string Code, string Vars)[] X64Pairs =
    [
        ("edk2-x86_64-code.fd", "edk2-i386-vars.fd"),
        ("OVMF_CODE_4M.fd", "OVMF_VARS_4M.fd"),
        ("OVMF_CODE.4m.fd", "OVMF_VARS.4m.fd"),
        ("OVMF_CODE.fd", "OVMF_VARS.fd"),
        ("OVMF.fd", ""),
    ];

    private static readonly (string Code, string Vars)[] Arm64Pairs =
    [
        ("edk2-aarch64-code.fd", "edk2-aarch64-vars.fd"),
        ("AAVMF_CODE.fd", "AAVMF_VARS.fd"),
        ("QEMU_EFI.fd", ""),
    ];

    /// <summary>
    /// Locates UEFI firmware files for <paramref name="architecture"/> on <paramref name="platform"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <param name="platform">Current host platform.</param>
    /// <param name="qemuExecutablePath">Optional resolved QEMU binary path (its sibling <c>share/</c> folder is probed first).</param>
    /// <param name="explicitCodePath">Optional explicit firmware code image path.</param>
    /// <param name="explicitVarsPath">Optional explicit firmware NVRAM template path.</param>
    /// <returns>The resolved <see cref="QemuUefiFirmware"/>, or <see langword="null"/> if none was found.</returns>
    public static QemuUefiFirmware? FindFirmware(
        TargetArchitecture architecture,
        HostPlatform platform,
        string? qemuExecutablePath = null,
        string? explicitCodePath = null,
        string? explicitVarsPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitCodePath))
        {
            var fullCode = Path.GetFullPath(explicitCodePath);
            if (!File.Exists(fullCode))
            {
                throw new FileNotFoundException($"Explicit UEFI firmware code image not found: '{fullCode}'.", fullCode);
            }

            string? fullVars = null;
            if (!string.IsNullOrWhiteSpace(explicitVarsPath))
            {
                fullVars = Path.GetFullPath(explicitVarsPath);
                if (!File.Exists(fullVars))
                {
                    throw new FileNotFoundException($"Explicit UEFI firmware vars image not found: '{fullVars}'.", fullVars);
                }
            }

            return new QemuUefiFirmware(fullCode, fullVars);
        }

        var searchDirs = GetCandidateDirectories(platform, qemuExecutablePath);
        var pairs = architecture == TargetArchitecture.Arm64 ? Arm64Pairs : X64Pairs;

        foreach (var dir in searchDirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (var (codeName, varsName) in pairs)
            {
                var codePath = Path.Combine(dir, codeName);
                if (!File.Exists(codePath))
                {
                    continue;
                }

                string? varsPath = null;
                if (!string.IsNullOrEmpty(varsName))
                {
                    var candidateVars = Path.Combine(dir, varsName);
                    if (File.Exists(candidateVars))
                    {
                        varsPath = Path.GetFullPath(candidateVars);
                    }
                }

                return new QemuUefiFirmware(Path.GetFullPath(codePath), varsPath);
            }
        }

        return null;
    }

    /// <summary>
    /// Creates or refreshes a private per-VM writable NVRAM variables file inside <paramref name="vmStateDirectory"/>.
    /// </summary>
    /// <param name="firmware">Resolved firmware pair.</param>
    /// <param name="vmStateDirectory">Private per-VM directory.</param>
    /// <param name="resetBlankNvram">When <see langword="true"/>, overwrites any existing NVRAM copy with a fresh blank template.</param>
    /// <returns>The path to the writable NVRAM copy, or <see langword="null"/> if the firmware uses a single combined flash image.</returns>
    public static string? PreparePerVmVars(QemuUefiFirmware firmware, string vmStateDirectory, bool resetBlankNvram = true)
    {
        ArgumentNullException.ThrowIfNull(firmware);
        ArgumentException.ThrowIfNullOrWhiteSpace(vmStateDirectory);

        if (string.IsNullOrWhiteSpace(firmware.VarsTemplatePath))
        {
            return null;
        }

        var fullVmDir = Path.GetFullPath(vmStateDirectory);
        Directory.CreateDirectory(fullVmDir);
        var destPath = Path.Combine(fullVmDir, "uefi-vars.fd");
        if (resetBlankNvram || !File.Exists(destPath))
        {
            File.Copy(firmware.VarsTemplatePath, destPath, overwrite: true);
        }

        return destPath;
    }

    internal static IReadOnlyList<string> GetCandidateDirectories(HostPlatform platform, string? qemuExecutablePath)
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(platform == HostPlatform.Windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void AddDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                var full = Path.GetFullPath(path);
                if (seen.Add(full))
                {
                    dirs.Add(full);
                }
            }
            catch
            {
                // Ignore malformed paths.
            }
        }

        if (!string.IsNullOrWhiteSpace(qemuExecutablePath))
        {
            var exeDir = Path.GetDirectoryName(qemuExecutablePath);
            if (!string.IsNullOrEmpty(exeDir))
            {
                AddDir(Path.Combine(exeDir, "share"));
                AddDir(Path.Combine(exeDir, "share", "qemu"));
                AddDir(Path.Combine(exeDir, "..", "share", "qemu"));
            }
        }

        switch (platform)
        {
            case HostPlatform.Windows:
                AddDir(@"C:\Program Files\qemu\share");
                AddDir(@"C:\Program Files (x86)\qemu\share");
                break;

            case HostPlatform.MacOS:
                AddDir("/opt/homebrew/share/qemu");
                AddDir("/usr/local/share/qemu");
                break;

            default:
                AddDir("/usr/share/OVMF");
                AddDir("/usr/share/edk2/ovmf");
                AddDir("/usr/share/edk2-ovmf/x64");
                AddDir("/usr/share/edk2/x64");
                AddDir("/usr/share/AAVMF");
                AddDir("/usr/share/edk2/aarch64");
                AddDir("/usr/share/qemu-efi-aarch64");
                AddDir("/usr/share/qemu");
                break;
        }

        return dirs;
    }
}
