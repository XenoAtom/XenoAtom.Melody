// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Threading;
using System.Threading.Tasks;
using LibObjectFile.PE;
using XenoAtom.Melody.Builder.Disk;

namespace XenoAtom.Melody.Builder.Native;

/// <summary>
/// Options for cross-building Melody's freestanding UEFI bootloader (<c>BOOTX64.EFI</c> / <c>BOOTAA64.EFI</c>) with Zig.
/// </summary>
public sealed class NativeUefiBootBuildOptions
{
    /// <summary>Gets or sets the directory containing <c>src/native/melody_boot/melody_boot.c</c>.</summary>
    public required string SourceDirectory { get; init; }

    /// <summary>Gets or sets the output PE/COFF EFI binary path (for example <c>out/BOOTX64.EFI</c>).</summary>
    public required string OutputFilePath { get; init; }

    /// <summary>Gets or sets the target CPU architecture (<see cref="TargetArchitecture.X64"/> or <see cref="TargetArchitecture.Arm64"/>).</summary>
    public TargetArchitecture TargetArchitecture { get; set; } = TargetArchitecture.X64;

    /// <summary>Gets or sets an explicit path to the <c>zig</c> executable (auto-resolved from cache or <c>PATH</c> when null).</summary>
    public string? ZigExecutablePath { get; set; }

    /// <summary>Gets or sets whether to verify the resulting PE/COFF image with <see cref="NativeUefiBootBuilder.AuditUefiBinary"/>. Defaults to <see langword="true"/>.</summary>
    public bool VerifyPeAudit { get; set; } = true;
}

/// <summary>
/// Result of auditing a UEFI PE/COFF application binary with <c>LibObjectFile.PE</c>.
/// </summary>
/// <param name="IsValid">Whether the binary passed all freestanding UEFI application checks.</param>
/// <param name="Machine">PE COFF machine type.</param>
/// <param name="Subsystem">PE optional header subsystem.</param>
/// <param name="ImportCount">Number of imported DLLs in the PE import directory (must be 0).</param>
/// <param name="Violations">List of audit violations (empty when valid).</param>
public sealed record UefiPeAuditResult(
    bool IsValid,
    Machine Machine,
    Subsystem Subsystem,
    int ImportCount,
    IReadOnlyList<string> Violations);

/// <summary>
/// Result of building Melody's freestanding UEFI application binary.
/// </summary>
/// <param name="OutputFilePath">Path to the built <c>.efi</c> binary.</param>
/// <param name="ZigExecutablePath">Zig executable path used.</param>
/// <param name="Arguments">Exact argument vector passed to Zig.</param>
/// <param name="PeAudit">Optional PE/COFF audit result.</param>
public sealed record NativeUefiBootBuildResult(
    string OutputFilePath,
    string ZigExecutablePath,
    IReadOnlyList<string> Arguments,
    UefiPeAuditResult? PeAudit);

/// <summary>
/// Cross-builds Melody's freestanding UEFI bootloader (<c>BOOTX64.EFI</c> / <c>BOOTAA64.EFI</c>) directly
/// from C using the pinned Zig toolchain (<c>zig cc -target x86_64-uefi|aarch64-uefi</c>) and verifies
/// the resulting PE32+ EFI application using <c>LibObjectFile.PE</c>.
/// </summary>
public static class NativeUefiBootBuilder
{
    /// <summary>
    /// Returns the Zig UEFI target triple for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target architecture.</param>
    /// <returns><c>x86_64-uefi</c> or <c>aarch64-uefi</c>.</returns>
    public static string GetZigUefiTargetTriple(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "x86_64-uefi",
        TargetArchitecture.Arm64 => "aarch64-uefi",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Builds the exact deterministic argument vector passed to <c>zig</c> to cross-compile the UEFI application.
    /// </summary>
    /// <param name="sourceFiles">Ordered list of C source files.</param>
    /// <param name="outputFilePath">Output <c>.efi</c> path.</param>
    /// <param name="architecture">Target architecture.</param>
    /// <returns>Argument vector starting with <c>cc</c>.</returns>
    public static IReadOnlyList<string> BuildCompileArguments(
        IReadOnlyList<string> sourceFiles,
        string outputFilePath,
        TargetArchitecture architecture)
    {
        ArgumentNullException.ThrowIfNull(sourceFiles);
        if (sourceFiles.Count == 0)
        {
            throw new ArgumentException("At least one UEFI bootloader source file is required.", nameof(sourceFiles));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(outputFilePath);

        var args = new List<string>
        {
            "cc",
            "-target",
            GetZigUefiTargetTriple(architecture),
            "-ffreestanding",
            "-nostdlib",
            "-fno-stack-protector",
            "-fno-stack-check",
            "-mno-stack-arg-probe",
            architecture == TargetArchitecture.X64 ? "-mno-red-zone" : "-ffixed-x18",
            "-fno-builtin",
            "-fshort-wchar",
            "-g0",
            "-s", // Zig otherwise embeds a randomly named staging PDB even with -g0.
            "-O2",
            "-Wall",
            "-Wextra",
            "-Werror",
            "-o",
            Path.GetFullPath(outputFilePath),
        };

        args.AddRange(sourceFiles.Select(Path.GetFullPath));
        return args;
    }

    private static Machine GetMachine(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => Machine.Amd64,
        TargetArchitecture.Arm64 => Machine.Arm64,
        _ => throw new ArgumentOutOfRangeException(nameof(architecture)),
    };

    // The Linux EFI stub is not our chainloader: e.g. the pinned kernels need no base relocations.
    internal static void ValidateEfiStub(byte[] kernel, TargetArchitecture architecture)
    {
        try
        {
            using var reader = new PEReader(new MemoryStream(kernel, writable: false));
            var headers = reader.PEHeaders;
            if (headers.CoffHeader.Machine == GetMachine(architecture) &&
                headers.PEHeader is { Magic: PEMagic.PE32Plus, Subsystem: Subsystem.EfiApplication, AddressOfEntryPoint: > 0 })
                return;
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidDataException("Kernel lacks a readable EFI stub. Select a CONFIG_EFI_STUB kernel.", ex);
        }

        throw new InvalidDataException($"Expected a {architecture} PE32+ EFI application kernel. Check --arch and --flavor.");
    }

    /// <summary>
    /// Audits a PE/COFF UEFI application binary using <c>LibObjectFile.PE</c> to verify PE32+,
    /// expected architecture (<c>AMD64</c>/<c>ARM64</c>), <c>IMAGE_SUBSYSTEM_EFI_APPLICATION</c>,
    /// executable entry point, relocation support, and no external DLL imports.
    /// </summary>
    /// <param name="peBytes">Raw PE/COFF binary bytes.</param>
    /// <param name="expectedArchitecture">Expected target CPU architecture.</param>
    /// <returns>The structured <see cref="UefiPeAuditResult"/>.</returns>
    public static UefiPeAuditResult AuditUefiBinary(byte[] peBytes, TargetArchitecture expectedArchitecture)
    {
        ArgumentNullException.ThrowIfNull(peBytes);
        var violations = new List<string>();

        using var ms = new MemoryStream(peBytes, writable: false);
        if (!PEFile.TryRead(ms, out var pe, out var diagnostics))
        {
            var reason = diagnostics is { Messages.Count: > 0 }
                ? string.Join("; ", diagnostics.Messages.Select(static m => m.Message))
                : "Failed to parse PE/COFF binary.";
            violations.Add(reason);
            return new UefiPeAuditResult(false, Machine.Unknown, Subsystem.Unknown, 0, violations);
        }

        if (!pe.IsPE32Plus)
        {
            violations.Add($"Expected PE32+ image, found '{pe.OptionalHeader.Magic}'.");
        }

        var expectedMachine = GetMachine(expectedArchitecture);

        if (pe.CoffHeader.Machine != expectedMachine)
        {
            violations.Add($"Expected PE machine '{expectedMachine}', found '{pe.CoffHeader.Machine}'.");
        }

        if (pe.OptionalHeader.Subsystem != Subsystem.EfiApplication)
        {
            violations.Add($"Expected PE subsystem '{Subsystem.EfiApplication}', found '{pe.OptionalHeader.Subsystem}'.");
        }

        var characteristics = pe.CoffHeader.Characteristics;
        if ((characteristics & Characteristics.ExecutableImage) == 0 ||
            (characteristics & (Characteristics.Dll | Characteristics.Bit32Machine)) != 0)
            violations.Add("Expected a 64-bit executable PE image, not a DLL.");

        if ((characteristics & Characteristics.RelocsStripped) != 0 ||
            pe.Directories.BaseRelocation?.Content.OfType<PEBaseRelocationBlock>()
                .Any(static block => block.Relocations.Any(static r => r.Type == PEBaseRelocationType.Dir64)) != true)
            violations.Add("Melody's LoadFile2 callback requires PE base relocations.");

        uint entry = pe.OptionalHeader.AddressOfEntryPoint.RVA();
        bool validEntry = false;
        foreach (var section in pe.Sections)
        {
            var flags = section.Characteristics;
            if ((flags & SectionCharacteristics.MemExecute) == 0) continue;
            if ((flags & SectionCharacteristics.MemWrite) != 0)
                violations.Add($"Executable section '{section.Name}' is writable.");

            uint start = section.RVA;
            if (entry >= start && entry < pe.OptionalHeader.SizeOfImage && entry - start < section.VirtualSize &&
                entry - start < section.Size && section.Position + (entry - start) < (ulong)peBytes.Length &&
                (flags & SectionCharacteristics.ContainsCode) != 0)
                validEntry = true;
        }

        if (entry == 0 || !validEntry)
            violations.Add("UEFI entry point must be backed by executable code in the PE file.");

        int importCount = pe.Directories.Import?.Entries.Count ?? 0;
        if (importCount > 0 || pe.Directories.DelayImport is not null ||
            pe.Directories.BoundImport is not null || pe.Directories.ImportAddressTableDirectory is not null)
        {
            violations.Add($"Freestanding UEFI loader must have zero PE DLL imports (found {importCount}).");
        }

        return new UefiPeAuditResult(
            violations.Count == 0,
            pe.CoffHeader.Machine,
            pe.OptionalHeader.Subsystem,
            importCount,
            violations);
    }

    /// <summary>
    /// Cross-builds Melody's freestanding UEFI bootloader with Zig and verifies the emitted PE32+ EFI image.
    /// </summary>
    /// <param name="options">Build options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Build and audit metadata.</returns>
    public static async Task<NativeUefiBootBuildResult> BuildAsync(
        NativeUefiBootBuildOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var sourceDir = Path.GetFullPath(options.SourceDirectory);
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"UEFI bootloader source directory not found: '{sourceDir}'.");
        }

        var sourceFiles = Directory.EnumerateFiles(sourceDir, "*.c", SearchOption.TopDirectoryOnly)
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToList();
        if (sourceFiles.Count == 0)
        {
            throw new InvalidOperationException($"No C source files found in '{sourceDir}'.");
        }

        var zigExe = NativeShimBuilder.FindZigExecutable(options.ZigExecutablePath);
        if (zigExe is null)
        {
            throw new FileNotFoundException(
                "Zig executable not found. Provide --zig <path>, install zig on PATH, or run via melody-builder dev.");
        }

        var outputPath = Path.GetFullPath(options.OutputFilePath);
        var outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        var stagingPath = Path.Combine(
            outputDir ?? Directory.GetCurrentDirectory(),
            $".{Path.GetFileName(outputPath)}.{Guid.NewGuid():N}.efi");
        var zigCacheDir = Path.Combine(Path.GetTempPath(), "melody-zig-cache");
        Directory.CreateDirectory(zigCacheDir);

        try
        {
            var args = BuildCompileArguments(sourceFiles, stagingPath, options.TargetArchitecture);
            var psi = new ProcessStartInfo
            {
                FileName = zigExe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.Environment["ZIG_LOCAL_CACHE_DIR"] = zigCacheDir;
            psi.Environment["ZIG_GLOBAL_CACHE_DIR"] = zigCacheDir;
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException($"Failed to start Zig compiler '{zigExe}'.");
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
                    $"Zig UEFI bootloader build failed (exit code {process.ExitCode}).\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            }

            UefiPeAuditResult? audit = null;
            if (options.VerifyPeAudit)
            {
                var peBytes = await File.ReadAllBytesAsync(stagingPath, cancellationToken).ConfigureAwait(false);
                audit = AuditUefiBinary(peBytes, options.TargetArchitecture);
                if (!audit.IsValid)
                {
                    throw new InvalidDataException(
                        $"Built UEFI bootloader '{outputPath}' failed PE audit:\n - {string.Join("\n - ", audit.Violations)}");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(stagingPath, outputPath, overwrite: true);
            return new NativeUefiBootBuildResult(outputPath, zigExe, args, audit);
        }
        finally
        {
            try
            {
                if (File.Exists(stagingPath))
                {
                    File.Delete(stagingPath);
                }

                var stagingPdb = Path.ChangeExtension(stagingPath, ".pdb");
                if (File.Exists(stagingPdb))
                {
                    File.Delete(stagingPdb);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
