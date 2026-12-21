// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using XenoAtom.Melody.Builder.Alpine;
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
        ("edk2-x86_64-code.fd", "edk2-x86_64-vars.fd"),
    ];

    private static readonly (string Code, string Vars)[] Arm64Pairs =
    [
        ("edk2-aarch64-code.fd", "edk2-aarch64-vars.fd"),
        ("AAVMF_CODE.fd", "AAVMF_VARS.fd"),
        ("edk2-aarch64-code.fd", "edk2-arm-vars.fd"),
        ("QEMU_EFI-pflash.raw", "vars-template-pflash.raw"),
    ];

    /// <summary>
    /// Locates UEFI firmware files for <paramref name="architecture"/> on <paramref name="platform"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <param name="platform">Current host platform.</param>
    /// <param name="qemuExecutablePath">Optional resolved QEMU binary path (its sibling <c>share/</c> folder is probed first).</param>
    /// <param name="explicitCodePath">Optional explicit firmware code image path.</param>
    /// <param name="explicitVarsPath">Optional explicit firmware NVRAM template path.</param>
    /// <returns>A complete split firmware pair, or <see langword="null"/> if auto-discovery found none.</returns>
    /// <exception cref="ArgumentException">Variables were supplied without code or a path is empty.</exception>
    /// <exception cref="FileNotFoundException">An explicit file does not exist.</exception>
    /// <exception cref="InvalidDataException">The selected pair cannot be used with the target flash layout.</exception>
    public static QemuUefiFirmware? FindFirmware(
        TargetArchitecture architecture,
        HostPlatform platform,
        string? qemuExecutablePath = null,
        string? explicitCodePath = null,
        string? explicitVarsPath = null)
    {
        var pairs = architecture switch
        {
            TargetArchitecture.X64 => X64Pairs,
            TargetArchitecture.Arm64 => Arm64Pairs,
            _ => throw new ArgumentOutOfRangeException(nameof(architecture)),
        };
        if (explicitVarsPath is not null && explicitCodePath is null)
            throw new ArgumentException("--firmware-vars requires --firmware-code.", nameof(explicitVarsPath));

        if (explicitCodePath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(explicitCodePath);
            var code = Path.GetFullPath(explicitCodePath);
            if (!File.Exists(code)) throw new FileNotFoundException("Explicit UEFI code image not found.", code);

            string? vars;
            if (explicitVarsPath is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(explicitVarsPath);
                vars = Path.GetFullPath(explicitVarsPath);
                if (!File.Exists(vars)) throw new FileNotFoundException("Explicit UEFI variables template not found.", vars);
            }
            else
            {
                vars = pairs.Where(pair => string.Equals(pair.Code, Path.GetFileName(code), StringComparison.OrdinalIgnoreCase))
                    .Select(pair => Path.Combine(Path.GetDirectoryName(code)!, pair.Vars)).FirstOrDefault(File.Exists);
                if (vars is null)
                    throw new InvalidDataException($"No matching NVRAM template beside '{code}'. Pass --firmware-vars <template> for dev --uefi.");
            }

            return ValidatePair(architecture, code, vars);
        }

        foreach (var dir in GetCandidateDirectories(platform, qemuExecutablePath))
        {
            foreach (var (codeName, varsName) in pairs)
            {
                var code = Path.Combine(dir, codeName);
                var vars = Path.Combine(dir, varsName);
                if (!File.Exists(code) || !File.Exists(vars)) continue;
                try { return ValidatePair(architecture, code, vars); }
                catch (InvalidDataException) { /* Continue looking for a complete, usable pair. */ }
            }
        }

        return null;
    }

    private static QemuUefiFirmware ValidatePair(TargetArchitecture architecture, string code, string vars)
    {
        long codeSize = new FileInfo(code).Length;
        long varsSize = new FileInfo(vars).Length;
        if (string.Equals(code, vars, StringComparison.OrdinalIgnoreCase) || codeSize == 0 || varsSize == 0)
            throw new InvalidDataException("Firmware code and NVRAM template must be distinct, non-empty files.");
        if (architecture == TargetArchitecture.Arm64 && (codeSize != 64L << 20 || varsSize != 64L << 20))
            throw new InvalidDataException("QEMU Arm virt requires two 64 MiB raw pflash images. Supply a matching AAVMF_CODE.fd and AAVMF_VARS.fd.");
        return new QemuUefiFirmware(code, vars);
    }

    internal static string GetVmVarsPath(string vmStateDirectory) => Path.Combine(Path.GetFullPath(vmStateDirectory), "uefi-vars.fd");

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

        var destPath = GetVmVarsPath(vmStateDirectory);
        HostPathSafety.RejectLinks(destPath);
        if (string.Equals(destPath, Path.GetFullPath(firmware.CodePath), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destPath, Path.GetFullPath(firmware.VarsTemplatePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Private VM variables must not replace the firmware or template.");

        if (resetBlankNvram || !File.Exists(destPath))
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(vmStateDirectory);
            else Directory.CreateDirectory(vmStateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Do not inherit a system template's read-only file mode, or truncate a previous store on a failed copy.
            var temp = destPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                using (var src = File.OpenRead(firmware.VarsTemplatePath))
                using (var dst = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    src.CopyTo(dst);
                File.Move(temp, destPath, overwrite: resetBlankNvram);
            }
            finally
            {
                File.Delete(temp);
            }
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
                AddDir("/usr/share/edk2/armvirt");
                AddDir("/usr/share/edk2-ovmf/aarch64");
                AddDir("/usr/share/qemu-efi-aarch64");
                AddDir("/usr/share/qemu");
                break;
        }

        return dirs;
    }
}
