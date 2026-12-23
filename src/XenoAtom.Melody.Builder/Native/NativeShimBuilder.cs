// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Elf;

namespace XenoAtom.Melody.Builder.Native;

/// <summary>
/// Options for cross-building the freestanding <c>libxenoatom_melody_linux.so</c> native shim with Zig.
/// </summary>
public sealed class NativeShimBuildOptions
{
    /// <summary>
    /// Gets or sets the directory containing <c>src/native/xenoatom_melody_linux</c> source files (<c>*.c</c>, <c>*.S</c>).
    /// </summary>
    public required string SourceDirectory { get; init; }

    /// <summary>
    /// Gets or sets the output shared library file path (for example <c>out/x64/libxenoatom_melody_linux.so</c>).
    /// </summary>
    public required string OutputFilePath { get; init; }

    /// <summary>
    /// Gets or sets the target CPU architecture (<see cref="TargetArchitecture.X64"/> or <see cref="TargetArchitecture.Arm64"/>).
    /// </summary>
    public TargetArchitecture TargetArchitecture { get; set; } = TargetArchitecture.X64;

    /// <summary>
    /// Gets or sets an explicit path to the <c>zig</c> executable. If null, <see cref="NativeShimBuilder"/> resolves it from
    /// cache or <c>PATH</c>.
    /// </summary>
    public string? ZigExecutablePath { get; set; }

    /// <summary>
    /// Gets or sets the ELF <c>DT_SONAME</c> to embed into the compiled shared object.
    /// Defaults to <c>libxenoatom_melody_linux.so.1</c>.
    /// </summary>
    public string Soname { get; set; } = "libxenoatom_melody_linux.so.1";

    /// <summary>
    /// Gets or sets whether to run <see cref="ElfInspector.AuditFreestandingShim"/> on the produced binary.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    public bool VerifyElfAudit { get; set; } = true;
}

/// <summary>
/// Result of cross-compiling and auditing <c>libxenoatom_melody_linux.so</c>.
/// </summary>
/// <param name="OutputFilePath">Path to the built shared library.</param>
/// <param name="ZigExecutablePath">Zig executable path used for the build.</param>
/// <param name="Arguments">Exact argument vector passed to Zig.</param>
/// <param name="ElfInspection">ELF64 inspection result of the built binary.</param>
/// <param name="ElfAudit">Freestanding shim ELF audit result.</param>
public sealed record NativeShimBuildResult(
    string OutputFilePath,
    string ZigExecutablePath,
    IReadOnlyList<string> Arguments,
    ElfInspectionResult? ElfInspection,
    ElfAuditResult? ElfAudit);

/// <summary>
/// Cross-builds the freestanding <c>libxenoatom_melody_linux.so</c> native shim using a locally installed Zig toolchain
/// (<c>zig cc -nostdlib -ffreestanding -fPIC -shared</c>) and audits the resulting ELF64 binary with <see cref="ElfInspector"/>.
/// </summary>
public static class NativeShimBuilder
{
    /// <summary>
    /// Returns the Zig target triple for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target architecture.</param>
    /// <returns><c>x86_64-linux-musl</c> or <c>aarch64-linux-musl</c>.</returns>
    public static string GetZigTargetTriple(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "x86_64-linux-musl",
        TargetArchitecture.Arm64 => "aarch64-linux-musl",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Returns the current host RID matching keys in <c>substrate.lock.json</c> (<c>win-x64</c>, <c>linux-x64</c>, <c>linux-arm64</c>, <c>osx-arm64</c>).
    /// </summary>
    /// <returns>The host runtime identifier.</returns>
    public static string GetCurrentHostRid()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : "linux";

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException($"Unsupported host architecture: {RuntimeInformation.OSArchitecture}."),
        };

        return $"{os}-{arch}";
    }

    /// <summary>
    /// Builds the exact deterministic argument vector passed to <c>zig</c> to cross-compile the freestanding shim.
    /// </summary>
    /// <param name="sourceFiles">Ordered list of C/assembly source files.</param>
    /// <param name="includeDirectory">Header include directory.</param>
    /// <param name="outputFilePath">Output <c>.so</c> path.</param>
    /// <param name="architecture">Target architecture.</param>
    /// <param name="soname">ELF <c>DT_SONAME</c> value.</param>
    /// <returns>Argument vector starting with <c>cc</c>.</returns>
    public static IReadOnlyList<string> BuildCompileArguments(
        IReadOnlyList<string> sourceFiles,
        string includeDirectory,
        string outputFilePath,
        TargetArchitecture architecture,
        string soname = "libxenoatom_melody_linux.so.1")
    {
        ArgumentNullException.ThrowIfNull(sourceFiles);
        if (sourceFiles.Count == 0)
        {
            throw new ArgumentException("At least one native source file is required.", nameof(sourceFiles));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(includeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(soname);
        if (soname.IndexOfAny([',', '/', '\\', '\0', '\r', '\n']) >= 0)
            throw new ArgumentException("SONAME must be a single filename without linker-option separators.", nameof(soname));

        var args = new List<string>
        {
            "cc",
            "-target",
            GetZigTargetTriple(architecture),
            "-nostdlib",
            "-ffreestanding",
            "-fPIC",
            "-shared",
            "-fno-stack-protector",
            "-fno-asynchronous-unwind-tables",
            "-fvisibility=hidden",
            "-O2",
            "-Wall",
            "-Wextra",
            "-Werror",
            $"-I{Path.GetFullPath(includeDirectory)}",
            "-Wl,-z,noexecstack",
            "-Wl,-z,relro",
            "-Wl,-z,now",
            "-Wl,--no-undefined",
            $"-Wl,-soname,{soname}",
            "-o",
            Path.GetFullPath(outputFilePath),
        };

        var mapPath = Path.Combine(Path.GetFullPath(includeDirectory), "xenoatom_melody_linux.map");
        if (File.Exists(mapPath))
        {
            args.Add($"-Wl,--version-script={mapPath}");
        }

        args.AddRange(sourceFiles.Select(Path.GetFullPath));
        return args;
    }

    /// <summary>
    /// Locates the <c>zig</c> executable from an explicit path, a cached extraction directory, or <c>PATH</c>.
    /// </summary>
    /// <param name="explicitPath">Optional explicit path to <c>zig</c>.</param>
    /// <param name="cacheToolsDirectory">Optional cache tools directory where extracted Zig toolchains reside.</param>
    /// <returns>Full path to <c>zig</c>, or <see langword="null"/> if not found.</returns>
    public static string? FindZigExecutable(string? explicitPath = null, string? cacheToolsDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }

        var exeName = OperatingSystem.IsWindows() ? "zig.exe" : "zig";

        if (!string.IsNullOrWhiteSpace(cacheToolsDirectory) && Directory.Exists(cacheToolsDirectory))
        {
            var match = Directory.EnumerateFiles(cacheToolsDirectory, exeName, SearchOption.AllDirectories)
                .OrderBy(static p => p, StringComparer.Ordinal)
                .FirstOrDefault();
            if (match is not null)
            {
                return Path.GetFullPath(match);
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir.Trim(), exeName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Cross-builds the native shim using Zig and verifies the resulting binary with <see cref="ElfInspector"/>.
    /// </summary>
    /// <param name="options">Build options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The build and audit result.</returns>
    public static async Task<NativeShimBuildResult> BuildAsync(
        NativeShimBuildOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var sourceDir = Path.GetFullPath(options.SourceDirectory);
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"Native shim source directory not found: '{sourceDir}'.");
        }

        var sourceFiles = Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly)
            .Where(static f =>
            {
                var name = Path.GetFileName(f);
                if (name.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return name.EndsWith(".c", StringComparison.OrdinalIgnoreCase) ||
                       name.EndsWith(".S", StringComparison.Ordinal) ||
                       name.EndsWith(".s", StringComparison.Ordinal);
            })
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToList();

        if (sourceFiles.Count == 0)
        {
            throw new FileNotFoundException($"No C or assembly source files found under '{sourceDir}'.");
        }

        var zigPath = FindZigExecutable(options.ZigExecutablePath);
        if (zigPath is null)
        {
            throw new FileNotFoundException(
                "Zig executable not found. Extract/install the pinned Zig toolchain and pass --zig <path> or put it on PATH.");
        }

        var outputPath = Path.GetFullPath(options.OutputFilePath);
        var outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var stagingPath = outputPath + ".tmp." + Guid.NewGuid().ToString("N") + ".so";
        var arguments = BuildCompileArguments(sourceFiles, sourceDir, stagingPath, options.TargetArchitecture, options.Soname);

        var psi = new ProcessStartInfo
        {
            FileName = zigPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to launch Zig process: '{zigPath}'.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
                try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                throw;
            }
            var stdout = await stdoutTask.ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Zig cross-build failed with exit code {process.ExitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            }

            ElfInspectionResult? elf = null;
            ElfAuditResult? audit = null;

            if (options.VerifyElfAudit)
            {
                elf = ElfInspector.InspectFile(stagingPath);
                var expectedMachine = options.TargetArchitecture == TargetArchitecture.X64
                    ? ElfMachine.X86_64
                    : ElfMachine.AArch64;
                audit = ElfInspector.AuditFreestandingShim(elf, expectedMachine);
                if (!audit.IsValid)
                {
                    throw new InvalidDataException(
                        $"Freestanding shim ELF audit failed for '{outputPath}':\n - {string.Join("\n - ", audit.Violations)}");
                }
            }

            File.Move(stagingPath, outputPath, overwrite: true);
            return new NativeShimBuildResult(outputPath, zigPath, arguments, elf, audit);
        }
        finally
        {
            if (File.Exists(stagingPath)) File.Delete(stagingPath);
        }
    }
}
