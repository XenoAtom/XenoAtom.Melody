// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Disk;

namespace XenoAtom.Melody.Builder.Qemu;

/// <summary>
/// Locates an existing QEMU system binary or installs it via the host's official package manager
/// (Windows <c>winget</c>, macOS <c>brew</c>, or Linux <c>apt-get</c>/<c>apk</c>/<c>dnf</c>/<c>pacman</c>)
/// when permitted.
/// </summary>
public static class QemuProvisioner
{
    /// <summary>
    /// Ensures a QEMU system executable is available for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <param name="explicitQemuPath">Optional user-specified QEMU executable path.</param>
    /// <param name="offline">When <see langword="true"/>, forbids network installation.</param>
    /// <param name="allowInstall">When <see langword="true"/>, attempts automatic installation if QEMU is missing.</param>
    /// <param name="logger">Logger for status output.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Full path to the QEMU system executable.</returns>
    /// <exception cref="FileNotFoundException">Thrown if QEMU cannot be located or installed.</exception>
    public static async Task<string> EnsureQemuAsync(
        TargetArchitecture architecture,
        string? explicitQemuPath,
        bool offline,
        bool allowInstall,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (!string.IsNullOrWhiteSpace(explicitQemuPath))
        {
            if (File.Exists(explicitQemuPath))
            {
                return Path.GetFullPath(explicitQemuPath);
            }

            throw new FileNotFoundException($"Specified QEMU executable not found: '{explicitQemuPath}'.", explicitQemuPath);
        }

        var existing = QemuProfileBuilder.FindQemuExecutable(architecture);
        if (existing is not null)
        {
            return existing;
        }

        var platform = QemuProfileOptions.DetectCurrentHostPlatform();
        if (allowInstall && !offline)
        {
            if (platform == HostPlatform.Windows && TryFindToolOnPath("winget.exe") is { } wingetPath)
            {
                logger.Info("QEMU not found; installing official QEMU via winget (SoftwareFreedomConservancy.QEMU)...");
                var exitCode = await RunInstallCommandAsync(
                    wingetPath,
                    ["install", "--id", "SoftwareFreedomConservancy.QEMU", "--exact", "--accept-package-agreements", "--accept-source-agreements"],
                    cancellationToken).ConfigureAwait(false);
                if (exitCode == 0 && QemuProfileBuilder.FindQemuExecutable(architecture) is { } installed)
                {
                    return installed;
                }
            }
            else if (platform == HostPlatform.MacOS && TryFindToolOnPath("brew") is { } brewPath)
            {
                logger.Info("QEMU not found; installing QEMU via Homebrew (brew install qemu)...");
                var exitCode = await RunInstallCommandAsync(brewPath, ["install", "qemu"], cancellationToken).ConfigureAwait(false);
                if (exitCode == 0 && QemuProfileBuilder.FindQemuExecutable(architecture) is { } installed)
                {
                    return installed;
                }
            }
            else if (platform == HostPlatform.Linux)
            {
                if (await TryInstallOnLinuxAsync(architecture, logger, cancellationToken).ConfigureAwait(false) &&
                    QemuProfileBuilder.FindQemuExecutable(architecture) is { } installed)
                {
                    return installed;
                }
            }
        }

        var exeName = architecture == TargetArchitecture.X64 ? "qemu-system-x86_64" : "qemu-system-aarch64";
        throw new FileNotFoundException(BuildInstallGuidance(exeName, architecture, platform), exeName);
    }

    internal static IReadOnlyList<(string Executable, string[] Arguments)>? GetLinuxInstallCommands(
        TargetArchitecture architecture,
        Func<string, string?> findTool,
        bool isRoot)
    {
        string? sudo = isRoot ? null : findTool("sudo");
        if (!isRoot && sudo is null)
        {
            return null;
        }

        (string Executable, string[] Arguments) Wrap(string tool, params string[] args)
        {
            if (sudo is null)
            {
                return (tool, args);
            }

            var combined = new string[args.Length + 1];
            combined[0] = tool;
            Array.Copy(args, 0, combined, 1, args.Length);
            return (sudo, combined);
        }

        if (findTool("apt-get") is { } aptGet)
        {
            var pkg = architecture == TargetArchitecture.X64 ? "qemu-system-x86" : "qemu-system-arm";
            return [Wrap(aptGet, "update"), Wrap(aptGet, "install", "-y", pkg)];
        }

        if (findTool("apk") is { } apk)
        {
            var pkg = architecture == TargetArchitecture.X64 ? "qemu-system-x86_64" : "qemu-system-aarch64";
            return [Wrap(apk, "add", "--no-cache", pkg)];
        }

        if (findTool("dnf") is { } dnf)
        {
            var pkg = architecture == TargetArchitecture.X64 ? "qemu-system-x86-core" : "qemu-system-aarch64-core";
            return [Wrap(dnf, "install", "-y", pkg)];
        }

        if (findTool("pacman") is { } pacman)
        {
            var pkg = architecture == TargetArchitecture.X64 ? "qemu-system-x86" : "qemu-system-aarch64";
            return [Wrap(pacman, "-Sy", "--noconfirm", pkg)];
        }

        return null;
    }

    internal static string BuildInstallGuidance(string executableName, TargetArchitecture architecture, HostPlatform platform) => platform switch
    {
        HostPlatform.Windows =>
            $"QEMU ('{executableName}.exe') was not found. Install it with: winget install SoftwareFreedomConservancy.QEMU (or set MELODY_QEMU_PATH).",
        HostPlatform.MacOS =>
            $"QEMU ('{executableName}') was not found. Install it with: brew install qemu (or set MELODY_QEMU_PATH).",
        _ =>
            architecture == TargetArchitecture.X64
                ? $"QEMU ('{executableName}') was not found. Install it with: sudo apt-get install -y qemu-system-x86 (Ubuntu/Debian), apk add qemu-system-x86_64 (Alpine), or sudo dnf install -y qemu-system-x86-core (Fedora), or set MELODY_QEMU_PATH."
                : $"QEMU ('{executableName}') was not found. Install it with: sudo apt-get install -y qemu-system-arm (Ubuntu/Debian), apk add qemu-system-aarch64 (Alpine), or sudo dnf install -y qemu-system-aarch64-core (Fedora), or set MELODY_QEMU_PATH.",
    };

    private static async Task<bool> TryInstallOnLinuxAsync(
        TargetArchitecture architecture,
        Logger logger,
        CancellationToken cancellationToken)
    {
        var isRoot = string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
        var commands = GetLinuxInstallCommands(architecture, TryFindToolOnPath, isRoot);
        if (commands is null || commands.Count == 0)
        {
            return false;
        }

        logger.Info($"QEMU not found; installing via Linux package manager ({commands[^1].Executable} {string.Join(' ', commands[^1].Arguments)})...");
        foreach (var (exe, args) in commands)
        {
            var rc = await RunInstallCommandAsync(exe, args, cancellationToken).ConfigureAwait(false);
            if (rc != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static string? TryFindToolOnPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var dir in new[] { "/usr/bin", "/bin", "/sbin", "/usr/sbin", "/usr/local/bin" })
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static async Task<int> RunInstallCommandAsync(
        string executable,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to launch '{executable}'.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }
}
