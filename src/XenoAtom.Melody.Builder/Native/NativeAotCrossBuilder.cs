// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Native;

/// <summary>
/// Cross-compiles Stage 1 NativeAOT (<c>XenoAtom.Melody.Bootstrap</c>) and publishes Stage 2 managed
/// assemblies (<c>XenoAtom.Melody.System</c>, <c>XenoAtom.Melody.DemoApp</c>) for Linux musl targets
/// directly from Windows, macOS, or Linux using the cached Zig toolchain and Alpine musl/libgcc packages.
/// </summary>
public static class NativeAotCrossBuilder
{
    private const string WrapperRevision = "v1";

    /// <summary>
    /// Returns the .NET Linux musl RID for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <returns><c>linux-musl-x64</c> or <c>linux-musl-arm64</c>.</returns>
    public static string GetLinuxMuslRid(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "linux-musl-x64",
        TargetArchitecture.Arm64 => "linux-musl-arm64",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Returns the Alpine musl dynamic linker path for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <returns><c>/lib/ld-musl-x86_64.so.1</c> or <c>/lib/ld-musl-aarch64.so.1</c>.</returns>
    public static string GetMuslDynamicLinkerPath(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "/lib/ld-musl-x86_64.so.1",
        TargetArchitecture.Arm64 => "/lib/ld-musl-aarch64.so.1",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Returns the Alpine musl SONAME for <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target guest architecture.</param>
    /// <returns><c>libc.musl-x86_64.so.1</c> or <c>libc.musl-aarch64.so.1</c>.</returns>
    public static string GetMuslLibcSoname(TargetArchitecture architecture) => architecture switch
    {
        TargetArchitecture.X64 => "libc.musl-x86_64.so.1",
        TargetArchitecture.Arm64 => "libc.musl-aarch64.so.1",
        _ => throw new ArgumentOutOfRangeException(nameof(architecture), architecture, "Unsupported target architecture."),
    };

    /// <summary>
    /// Cross-publishes a project of the OS, such as <c>/init</c> or the log service, as a dynamically linked Linux musl
    /// NativeAOT PIE executable using the cached Zig toolchain and Alpine <c>musl</c>/<c>libgcc</c> libraries.
    /// </summary>
    /// <param name="projectPath">Full path to the project. Its executable has the name of the project file.</param>
    /// <param name="outputPath">Destination path for the built ELF64 executable.</param>
    /// <param name="architecture">Target guest architecture.</param>
    /// <param name="zigExecutablePath">Path to the cached <c>zig</c> executable.</param>
    /// <param name="muslApkPath">Path to the verified cached Alpine <c>musl-*.apk</c>.</param>
    /// <param name="libgccApkPath">Path to the verified cached Alpine <c>libgcc-*.apk</c>.</param>
    /// <param name="toolsDir">Cache directory for extracted sysroot libraries and the compiled linker wrapper.</param>
    /// <param name="artifactsDirectory">Folder for the intermediate files (<c>--artifacts-path</c>), or <see langword="null"/> to use <c>bin/</c> and <c>obj/</c> of the projects.</param>
    /// <param name="offline">When <see langword="true"/>, passes <c>--no-restore</c> to avoid network access.</param>
    /// <param name="logger">Logger for progress output.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Path to the verified built binary.</returns>
    public static async Task<string> BuildNativeProgramAsync(
        string projectPath,
        string outputPath,
        TargetArchitecture architecture,
        string zigExecutablePath,
        string muslApkPath,
        string libgccApkPath,
        string toolsDir,
        string? artifactsDirectory,
        bool offline,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(zigExecutablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(muslApkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(libgccApkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolsDir);
        ArgumentNullException.ThrowIfNull(logger);

        if (!File.Exists(projectPath))
            throw new FileNotFoundException($"Project not found: '{projectPath}'.", projectPath);
        if (!File.Exists(zigExecutablePath))
            throw new FileNotFoundException($"Zig executable not found: '{zigExecutablePath}'.", zigExecutablePath);

        var rid = GetLinuxMuslRid(architecture);
        var (libcPath, libgccPath) = ExtractMuslSysroot(muslApkPath, libgccApkPath, architecture, toolsDir);
        var wrapperPath = await EnsureZigLinkerWrapperAsync(zigExecutablePath, libcPath, libgccPath, architecture, toolsDir, logger, cancellationToken).ConfigureAwait(false);
        var wrapperDir = Path.GetDirectoryName(wrapperPath)!;
        var wrapperName = Path.GetFileName(wrapperPath);

        var assemblyName = Path.GetFileNameWithoutExtension(projectPath);
        var programName = Path.GetFileName(outputPath);
        var publishDir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outputPath))!, $"publish-{programName}-{rid}");
        Directory.CreateDirectory(publishDir);

        // Remove stale native binary so MSBuild LinkNative always links with the current musl wrapper.
        var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var binDir = artifactsDirectory is null
            ? Path.Combine(projectDir, "bin", "Release", "net11.0", rid)
            : Path.Combine(Path.GetFullPath(artifactsDirectory), "bin", assemblyName, $"release_{rid}");
        var staleNativeBinary = Path.Combine(binDir, "native", assemblyName);
        if (File.Exists(staleNativeBinary))
        {
            File.Delete(staleNativeBinary);
        }

        logger.Info($"Cross-publishing NativeAOT '{programName}' ({rid}) using Zig...");

        var args = new List<string>
        {
            "publish",
            Path.GetFullPath(projectPath),
            "-c", "Release",
            "-r", rid,
            "-p:PublishAot=true",
            "-p:DisableUnsupportedError=true",
            "-p:StripSymbols=false",
            "-p:NativeDebugSymbols=false",
            "-p:LinkerFlavor=lld",
            $"-p:CppCompilerAndLinker={wrapperName}",
            "-p:RestoreIgnoreFailedSources=true",
            "-o", publishDir,
        };
        AddArtifactsDirectory(args, artifactsDirectory);
        if (offline)
        {
            args.Add("--no-restore");
        }

        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = wrapperDir + Path.PathSeparator + existingPath,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };

        var dotnetExe = ResolveDotNetExecutable();
        await RunProcessAsync(dotnetExe, args, projectDir, env, cancellationToken).ConfigureAwait(false);

        var builtProgram = Path.Combine(publishDir, assemblyName);
        if (!File.Exists(builtProgram))
        {
            throw new FileNotFoundException($"NativeAOT publish succeeded but expected binary was not produced: '{builtProgram}'.", builtProgram);
        }

        var programBytes = await File.ReadAllBytesAsync(builtProgram, cancellationToken).ConfigureAwait(false);
        ValidateNativeProgramElf(programBytes, architecture);

        var fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        var tempOutput = fullOutput + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(tempOutput, programBytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempOutput, fullOutput, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempOutput)) File.Delete(tempOutput);
        }

        var sizeMiB = (programBytes.Length / (1024.0 * 1024.0)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        logger.Info($"Built verified '{programName}' ({sizeMiB} MiB, dynamic musl PIE): '{fullOutput}'.");
        return fullOutput;
    }

    /// <summary>
    /// Publishes framework-dependent Stage 2 managed assemblies (<c>XenoAtom.Melody.System</c> and
    /// <c>XenoAtom.Melody.DemoApp</c>) into isolated <c>system/</c> and <c>demoapp/</c> subdirectories beneath
    /// <paramref name="outputDirectory"/> so <see cref="Runtime.MelodySharedFrameworkPacker"/> can construct the
    /// layered <c>XenoAtom.Melody.App</c> shared framework and clean per-app packages.
    /// </summary>
    public static async Task<(string SystemDirectory, string DemoAppDirectory)> PublishStage2SplitAsync(
        string repoRoot,
        string outputDirectory,
        TargetArchitecture architecture,
        string? artifactsDirectory,
        bool offline,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(logger);

        var fullOut = Path.GetFullPath(outputDirectory);
        if (Directory.Exists(fullOut))
        {
            Directory.Delete(fullOut, recursive: true);
        }

        var systemDir = Path.Combine(fullOut, "system");
        var demoAppDir = Path.Combine(fullOut, "demoapp");
        Directory.CreateDirectory(systemDir);
        Directory.CreateDirectory(demoAppDir);

        await PublishFrameworkDependentProjectAsync(
            repoRoot,
            Path.Combine(repoRoot, "src", "XenoAtom.Melody.System", "XenoAtom.Melody.System.csproj"),
            systemDir,
            architecture,
            artifactsDirectory,
            offline,
            logger,
            cancellationToken).ConfigureAwait(false);

        await PublishFrameworkDependentProjectAsync(
            repoRoot,
            Path.Combine(repoRoot, "src", "XenoAtom.Melody.DemoApp", "XenoAtom.Melody.DemoApp.csproj"),
            demoAppDir,
            architecture,
            artifactsDirectory,
            offline,
            logger,
            cancellationToken).ConfigureAwait(false);

        return (systemDir, demoAppDir);
    }

    /// <summary>
    /// Publishes a single framework-dependent managed project for <paramref name="architecture"/> into <paramref name="outputDirectory"/>.
    /// </summary>
    public static async Task PublishFrameworkDependentProjectAsync(
        string repoRoot,
        string projectPath,
        string outputDirectory,
        TargetArchitecture architecture,
        string? artifactsDirectory,
        bool offline,
        Logger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(logger);

        if (!File.Exists(projectPath))
        {
            throw new FileNotFoundException($"Managed project not found: '{projectPath}'.", projectPath);
        }

        var rid = GetLinuxMuslRid(architecture);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
        };

        logger.Info($"Publishing '{Path.GetFileNameWithoutExtension(projectPath)}' ({rid})...");
        var args = new List<string>
        {
            "publish",
            Path.GetFullPath(projectPath),
            "-c", "Release",
            "-r", rid,
            "--no-self-contained",
            "-p:RestoreIgnoreFailedSources=true",
            "-o", Path.GetFullPath(outputDirectory),
        };
        AddArtifactsDirectory(args, artifactsDirectory);
        if (offline)
        {
            args.Add("--no-restore");
        }

        var dotnetExe = ResolveDotNetExecutable();
        var projectDir = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        await RunProcessAsync(dotnetExe, args, projectDir, env, cancellationToken).ConfigureAwait(false);
    }

    private static void AddArtifactsDirectory(List<string> args, string? artifactsDirectory)
    {
        if (artifactsDirectory is null) return;
        args.Add("--artifacts-path");
        args.Add(Path.GetFullPath(artifactsDirectory));
    }

    /// <summary>
    /// Validates that <paramref name="programBytes"/> is a dynamically linked Linux musl PIE ELF64 binary
    /// capable of loading <c>libxenoatom_linux.so</c> via <c>dlopen</c>.
    /// </summary>
    /// <param name="programBytes">Raw ELF bytes.</param>
    /// <param name="architecture">Expected CPU architecture.</param>
    public static void ValidateNativeProgramElf(ReadOnlySpan<byte> programBytes, TargetArchitecture architecture)
    {
        var elf = ElfInspector.Inspect(programBytes);
        var expectedMachine = architecture == TargetArchitecture.X64 ? ElfMachine.X86_64 : ElfMachine.AArch64;
        if (elf.Machine != expectedMachine || !elf.IsLittleEndian || elf.FileType is not (ElfType.Executable or ElfType.SharedObject))
        {
            throw new InvalidDataException($"Built ELF program does not match target architecture {architecture}.");
        }

        var expectedInterp = GetMuslDynamicLinkerPath(architecture);
        if (!string.Equals(elf.Interpreter, expectedInterp, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Built program must be dynamically linked against '{expectedInterp}' so dlopen(libxenoatom_linux.so) works (got '{elf.Interpreter ?? "<static>"}').");
        }

        var expectedLibc = GetMuslLibcSoname(architecture);
        if (!elf.NeededLibraries.Contains(expectedLibc, StringComparer.Ordinal))
        {
            throw new InvalidDataException(
                $"Built program is missing required DT_NEEDED '{expectedLibc}' (found: {string.Join(", ", elf.NeededLibraries)}).");
        }
    }

    internal static (string LibcPath, string LibgccPath) ExtractMuslSysroot(
        string muslApkPath,
        string libgccApkPath,
        TargetArchitecture architecture,
        string toolsDir)
    {
        var archName = architecture == TargetArchitecture.X64 ? "x86_64" : "aarch64";
        var sysrootDir = Path.Combine(Path.GetFullPath(toolsDir), "aot-sysroot", archName);
        var libcSoname = GetMuslLibcSoname(architecture);
        var libcPath = Path.Combine(sysrootDir, libcSoname);
        var libgccPath = Path.Combine(sysrootDir, "libgcc_s.so.1");
        var markerPath = Path.Combine(sysrootDir, ".sysroot-stamp");
        var expectedStamp = $"{Path.GetFileName(muslApkPath)}|{Path.GetFileName(libgccApkPath)}";

        if (File.Exists(libcPath) && File.Exists(libgccPath) && File.Exists(markerPath) &&
            string.Equals(File.ReadAllText(markerPath).Trim(), expectedStamp, StringComparison.Ordinal))
        {
            return (libcPath, libgccPath);
        }

        Directory.CreateDirectory(sysrootDir);

        var fs = new UnixInMemoryFileSystem();
        using (var muslStream = File.OpenRead(muslApkPath))
        {
            ApkExtractor.ExtractToFileSystem(muslStream, fs, new ApkExtractionOptions { AllowAbsoluteSymlinks = true });
        }

        using (var libgccStream = File.OpenRead(libgccApkPath))
        {
            ApkExtractor.ExtractToFileSystem(libgccStream, fs, new ApkExtractionOptions { AllowAbsoluteSymlinks = true });
        }

        var interpPath = GetMuslDynamicLinkerPath(architecture);
        var libcBytes = ReadRegularFileFollowSymlinks(fs, interpPath);
        var libgccBytes = ReadRegularFileFollowSymlinks(fs, "/usr/lib/libgcc_s.so.1");

        File.WriteAllBytes(libcPath, libcBytes);
        File.WriteAllBytes(libgccPath, libgccBytes);
        File.WriteAllText(markerPath, expectedStamp);
        return (libcPath, libgccPath);
    }

    internal static async Task<string> EnsureZigLinkerWrapperAsync(
        string zigExecutablePath,
        string libcPath,
        string libgccPath,
        TargetArchitecture architecture,
        string toolsDir,
        Logger logger,
        CancellationToken cancellationToken)
    {
        var archTag = architecture == TargetArchitecture.X64 ? "x64" : "arm64";
        var hostRid = NativeShimBuilder.GetCurrentHostRid();
        var wrapperDir = Path.Combine(Path.GetFullPath(toolsDir), "aot-linker", hostRid);
        Directory.CreateDirectory(wrapperDir);

        var exeSuffix = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        var wrapperExe = Path.Combine(wrapperDir, $"melody-zig-cc-{archTag}{exeSuffix}");
        var sourceCode = GenerateWrapperCSource(zigExecutablePath, libcPath, libgccPath, architecture);
        var sourceHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(WrapperRevision + "\n" + sourceCode)));
        var stampPath = wrapperExe + ".sha256";

        if (File.Exists(wrapperExe) && File.Exists(stampPath) &&
            string.Equals(File.ReadAllText(stampPath).Trim(), sourceHash, StringComparison.Ordinal))
        {
            return wrapperExe;
        }

        var cSourcePath = Path.Combine(wrapperDir, $"melody-zig-cc-{archTag}.c");
        await File.WriteAllTextAsync(cSourcePath, sourceCode, Encoding.ASCII, cancellationToken).ConfigureAwait(false);

        logger.Info($"Compiling cached NativeAOT Zig linker wrapper ({hostRid} -> {archTag})...");
        await RunProcessAsync(
            zigExecutablePath,
            ["cc", "-O2", "-o", wrapperExe, cSourcePath],
            wrapperDir,
            env: null,
            cancellationToken).ConfigureAwait(false);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                wrapperExe,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        await File.WriteAllTextAsync(stampPath, sourceHash, Encoding.ASCII, cancellationToken).ConfigureAwait(false);
        return wrapperExe;
    }

    internal static string ResolveDotNetExecutable()
    {
        var exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath) &&
            string.Equals(Path.GetFileName(Environment.ProcessPath), exeName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            File.Exists(Environment.ProcessPath))
        {
            return Environment.ProcessPath;
        }

        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            var fromRoot = Path.Combine(dotnetRoot, exeName);
            if (File.Exists(fromRoot))
            {
                return fromRoot;
            }
        }

        return "dotnet";
    }

    internal static string GenerateWrapperCSource(
        string zigExecutablePath,
        string libcPath,
        string libgccPath,
        TargetArchitecture architecture)
    {
        var triple = NativeShimBuilder.GetZigTargetTriple(architecture);
        var dynamicLinker = GetMuslDynamicLinkerPath(architecture);
        var zigEscaped = EscapeCString(Path.GetFullPath(zigExecutablePath));
        var libcEscaped = EscapeCString(Path.GetFullPath(libcPath));
        var libgccEscaped = EscapeCString(Path.GetFullPath(libgccPath));

        var sb = new StringBuilder(2048);
        sb.AppendLine("#include <stdio.h>");
        sb.AppendLine("#include <stdlib.h>");
        sb.AppendLine("#include <string.h>");
        sb.AppendLine("#ifdef _WIN32");
        sb.AppendLine("#include <process.h>");
        sb.AppendLine("static char *quote_win_arg(const char *arg) {");
        sb.AppendLine("    size_t len = strlen(arg);");
        sb.AppendLine("    int need = (len == 0);");
        sb.AppendLine("    for (size_t i = 0; i < len; i++) {");
        sb.AppendLine("        if (arg[i] == ' ' || arg[i] == '\\t' || arg[i] == '\"') { need = 1; break; }");
        sb.AppendLine("    }");
        sb.AppendLine("    if (!need) return _strdup(arg);");
        sb.AppendLine("    char *buf = (char *)malloc(len * 2 + 3);");
        sb.AppendLine("    char *p = buf;");
        sb.AppendLine("    *p++ = '\"';");
        sb.AppendLine("    size_t bs = 0;");
        sb.AppendLine("    for (size_t i = 0; i < len; i++) {");
        sb.AppendLine("        if (arg[i] == '\\\\') { bs++; }");
        sb.AppendLine("        else if (arg[i] == '\"') {");
        sb.AppendLine("            for (size_t k = 0; k < bs * 2 + 1; k++) *p++ = '\\\\';");
        sb.AppendLine("            *p++ = '\"'; bs = 0;");
        sb.AppendLine("        } else {");
        sb.AppendLine("            for (size_t k = 0; k < bs; k++) *p++ = '\\\\';");
        sb.AppendLine("            bs = 0; *p++ = arg[i];");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    for (size_t k = 0; k < bs * 2; k++) *p++ = '\\\\';");
        sb.AppendLine("    *p++ = '\"'; *p = '\\0';");
        sb.AppendLine("    return buf;");
        sb.AppendLine("}");
        sb.AppendLine("#else");
        sb.AppendLine("#include <unistd.h>");
        sb.AppendLine("#endif");
        sb.AppendLine();
        sb.AppendLine("int main(int argc, char **argv) {");
        sb.AppendLine($"    const char *zig_path = \"{zigEscaped}\";");
        sb.AppendLine($"    const char *libc_path = \"{libcEscaped}\";");
        sb.AppendLine($"    const char *libgcc_path = \"{libgccEscaped}\";");
        sb.AppendLine("    int version_probe = 0;");
        sb.AppendLine("    for (int i = 1; i < argc; i++) {");
        sb.AppendLine("        if (strcmp(argv[i], \"-Wl,--version\") == 0 || strcmp(argv[i], \"--version\") == 0) { version_probe = 1; break; }");
        sb.AppendLine("    }");
        sb.AppendLine("    const char **out = (const char **)malloc(sizeof(char *) * (size_t)(argc + 16));");
        sb.AppendLine("    if (!out) return 1;");
        sb.AppendLine("    int n = 0;");
        sb.AppendLine("    out[n++] = zig_path;");
        sb.AppendLine("    out[n++] = \"cc\";");
        sb.AppendLine("    out[n++] = \"-target\";");
        sb.AppendLine($"    out[n++] = \"{triple}\";");
        sb.AppendLine("    if (!version_probe) {");
        sb.AppendLine("        out[n++] = \"-nodefaultlibs\";");
        sb.AppendLine($"        out[n++] = \"-Wl,-dynamic-linker,{dynamicLinker}\";");
        sb.AppendLine("    }");
        sb.AppendLine("    for (int i = 1; i < argc; i++) {");
        sb.AppendLine("        const char *a = argv[i];");
        sb.AppendLine("        if (strcmp(a, \"-Wl,-pie\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-Wl,--icf=all\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-Wl,--discard-all\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-fuse-ld=lld\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-fuse-ld=bfd\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-pthread\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-ldl\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-lrt\") == 0) continue;");
        sb.AppendLine("        if (strcmp(a, \"-lm\") == 0) continue;");
        sb.AppendLine("        if (strncmp(a, \"--target=\", 9) == 0) continue;");
        sb.AppendLine("        out[n++] = a;");
        sb.AppendLine("    }");
        sb.AppendLine("    if (!version_probe) {");
        sb.AppendLine("        out[n++] = libc_path;");
        sb.AppendLine("        out[n++] = libgcc_path;");
        sb.AppendLine("    }");
        sb.AppendLine("    out[n] = NULL;");
        sb.AppendLine("#ifdef _WIN32");
        sb.AppendLine("    const char **q = (const char **)malloc(sizeof(char *) * (size_t)(n + 1));");
        sb.AppendLine("    for (int i = 0; i < n; i++) q[i] = quote_win_arg(out[i]);");
        sb.AppendLine("    q[n] = NULL;");
        sb.AppendLine("    int rc = (int)_spawnv(_P_WAIT, zig_path, q);");
        sb.AppendLine("    return rc;");
        sb.AppendLine("#else");
        sb.AppendLine("    execv(zig_path, (char *const *)out);");
        sb.AppendLine("    perror(\"execv\");");
        sb.AppendLine("    return 127;");
        sb.AppendLine("#endif");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string EscapeCString(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static byte[] ReadRegularFileFollowSymlinks(UnixInMemoryFileSystem fs, string path)
    {
        var current = path;
        for (int depth = 0; depth < 8; depth++)
        {
            if (!fs.TryGetEntry(current, out var entry))
            {
                throw new InvalidDataException($"Required Alpine sysroot file '{path}' (resolved '{current}') not found in APK.");
            }

            if (entry is UnixFile file)
            {
                if (file.Content.Data is byte[] raw)
                {
                    return raw;
                }

                using var ms = new MemoryStream();
                file.Content.CopyTo(ms);
                return ms.ToArray();
            }

            if (entry is UnixSymbolicLink link)
            {
                var target = link.Target;
                if (target.StartsWith('/'))
                {
                    current = target;
                }
                else
                {
                    var dir = current[..Math.Max(1, current.LastIndexOf('/'))];
                    current = dir.EndsWith('/') ? dir + target : dir + "/" + target;
                }

                continue;
            }

            throw new InvalidDataException($"Alpine sysroot entry '{current}' is neither a regular file nor a symlink.");
        }

        throw new InvalidDataException($"Symlink loop resolving Alpine sysroot file '{path}'.");
    }

    internal static async Task RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        Dictionary<string, string>? env,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = v;
            }
        }

        // "dotnet test" sets this for everything that it starts. A new node of MSBuild then inherits the pipes below. It stays for the
        // next build, so the pipes would not end with the command, and the wait for their end neither.
        psi.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES");

        using var process = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (error) error.AppendLine(e.Data); };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start '{fileName}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception)
        {
            // On a busy computer this can miss a node of MSBuild: its parent is the build server, which can end by itself before its
            // children are listed. Such a node ends by itself too.
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10)); // Without the pipes, which another process can still hold.
            throw new OperationCanceledException($"Command '{fileName} {string.Join(' ', args.Take(4))}...' was canceled.", exception, cancellationToken);
        }

        if (process.ExitCode != 0)
        {
            var stderr = error.ToString().Trim();
            var stdout = output.ToString().Trim();
            var details = !string.IsNullOrEmpty(stderr) ? stderr : stdout;
            if (details.Length > 4000)
            {
                details = details[^4000..];
            }

            throw new InvalidOperationException($"Command '{fileName} {string.Join(' ', args.Take(4))}...' failed with exit code {process.ExitCode}:{Environment.NewLine}{details}");
        }
    }
}
