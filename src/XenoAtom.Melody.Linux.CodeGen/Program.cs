using System.Text.Json;
using XenoAtom.CommandLine;

namespace XenoAtom.Melody.Linux.CodeGen;

/// <summary>
/// Entrypoint for the <c>XenoAtom.Melody.Linux.CodeGen</c> spec-driven Linux syscall and UAPI generator/verifier CLI.
/// </summary>
public static class Program
{
    /// <summary>
    /// Runs the <c>XenoAtom.Melody.Linux.CodeGen</c> CLI.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>Process exit code (<c>0</c> on success, non-zero on error or drift).</returns>
    public static async Task<int> Main(string[] args)
    {
        var app = BuildCommandApp();
        return await app.RunAsync(args).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the configured <see cref="CommandApp"/> instance. Exposed for in-process CLI testing.
    /// </summary>
    /// <returns>The configured <see cref="CommandApp"/>.</returns>
    public static CommandApp BuildCommandApp()
    {
        const string _ = "";

        string? generateSpecsDir = null;
        string? generateOutDir = null;
        string? generateRepoRoot = null;

        string? verifySpecsDir = null;
        string? verifyRepoRoot = null;

        string? exportSpecsDir = null;
        string? exportOutFile = null;

        var app = new CodeGenCommandApp(() =>
        {
            generateSpecsDir = generateOutDir = generateRepoRoot = verifySpecsDir = verifyRepoRoot = exportSpecsDir = exportOutFile = null;
        })
        {
            new CommandUsage(),
            _,
            "Spec-driven Linux kernel syscall and UAPI code generator and drift verifier for XenoAtom.Melody.Linux.",
            _,
            new HelpOption(),
            _,
            "Commands:",
            new Command("generate", "Emit SyscallNumbers.g.cs, arch_x86_64.g.h, arch_aarch64.g.h (into --out or in-place into --repo)")
            {
                new CommandUsage(),
                _,
                { "specs=", "Directory containing uapi-spec.json and pinned .tbl syscall tables {DIR}", v => generateSpecsDir = v },
                { "out=", "Output directory for generated files and uapi-summary.json {DIR}", v => generateOutDir = v },
                { "repo=", "Repository root to update checked-in SyscallNumbers.g.cs and arch_*.g.h in place {ROOT}", v => generateRepoRoot = v },
                new HelpOption(),
                (ctx, _) =>
                {
                    if (string.IsNullOrWhiteSpace(generateSpecsDir))
                    {
                        ctx.Error.WriteLine("ERROR: --specs <dir> is required.");
                        return ValueTask.FromResult(1);
                    }

                    bool hasOut = !string.IsNullOrWhiteSpace(generateOutDir);
                    bool hasRepo = !string.IsNullOrWhiteSpace(generateRepoRoot);
                    if (hasOut == hasRepo)
                    {
                        ctx.Error.WriteLine("ERROR: Specify exactly one of --out <dir> or --repo <root>.");
                        return ValueTask.FromResult(1);
                    }

                    var bundle = UapiSpecLoader.LoadBundle(generateSpecsDir);

                    string csContent = CSharpSyscallEmitter.Emit(bundle);
                    string x64Header = NativeHeaderEmitter.EmitX86_64(bundle);
                    string arm64Header = NativeHeaderEmitter.EmitAArch64(bundle);

                    if (hasRepo)
                    {
                        string csPath = Path.Combine(generateRepoRoot!, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs");
                        string x64Path = Path.Combine(generateRepoRoot!, "src", "native", "xenoatom_melody_linux", "arch_x86_64.g.h");
                        string arm64Path = Path.Combine(generateRepoRoot!, "src", "native", "xenoatom_melody_linux", "arch_aarch64.g.h");

                        Directory.CreateDirectory(Path.GetDirectoryName(csPath)!);
                        Directory.CreateDirectory(Path.GetDirectoryName(x64Path)!);
                        MergedSyscallExporter.WriteDeterministicUtf8(csPath, csContent);
                        MergedSyscallExporter.WriteDeterministicUtf8(x64Path, x64Header);
                        MergedSyscallExporter.WriteDeterministicUtf8(arm64Path, arm64Header);

                        ctx.Out.WriteLine(
                            $"Updated 3 generated files in '{generateRepoRoot}' from Linux {bundle.Spec.Provenance.KernelVersion} " +
                            $"({bundle.Spec.Syscalls.Count} managed syscalls, {bundle.Spec.NativeShimSyscalls.Count} native shim syscalls).");
                        return ValueTask.FromResult(0);
                    }

                    var generated = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["SyscallNumbers.g.cs"] = csContent,
                        ["arch_x86_64.g.h"] = x64Header,
                        ["arch_aarch64.g.h"] = arm64Header,
                    };

                    var summary = MergedSyscallExporter.BuildSummary(bundle, generated);
                    string summaryJson = MergedSyscallExporter.SerializeSummary(summary);

                    Directory.CreateDirectory(generateOutDir!);
                    MergedSyscallExporter.WriteDeterministicUtf8(Path.Combine(generateOutDir!, "SyscallNumbers.g.cs"), csContent);
                    MergedSyscallExporter.WriteDeterministicUtf8(Path.Combine(generateOutDir!, "arch_x86_64.g.h"), x64Header);
                    MergedSyscallExporter.WriteDeterministicUtf8(Path.Combine(generateOutDir!, "arch_aarch64.g.h"), arm64Header);
                    MergedSyscallExporter.WriteDeterministicUtf8(Path.Combine(generateOutDir!, "uapi-summary.json"), summaryJson);

                    ctx.Out.WriteLine(
                        $"Generated 4 files in '{generateOutDir}' from Linux {bundle.Spec.Provenance.KernelVersion} " +
                        $"({bundle.Spec.Syscalls.Count} managed syscalls, {bundle.Spec.NativeShimSyscalls.Count} native shim syscalls).");
                    return ValueTask.FromResult(0);
                }
            },
            new Command("verify", "Verify zero syscall-number drift across XenoAtom.Melody.Linux/SyscallNumbers.g.cs and native arch_*.g.h headers")
            {
                new CommandUsage(),
                _,
                { "specs=", "Directory containing uapi-spec.json and pinned .tbl syscall tables {DIR}", v => verifySpecsDir = v },
                { "repo=", "Repository root directory {ROOT}", v => verifyRepoRoot = v },
                new HelpOption(),
                (ctx, _) =>
                {
                    if (string.IsNullOrWhiteSpace(verifySpecsDir))
                    {
                        ctx.Error.WriteLine("ERROR: --specs <dir> is required.");
                        return ValueTask.FromResult(1);
                    }

                    if (string.IsNullOrWhiteSpace(verifyRepoRoot))
                    {
                        ctx.Error.WriteLine("ERROR: --repo <root> is required.");
                        return ValueTask.FromResult(1);
                    }

                    var bundle = UapiSpecLoader.LoadBundle(verifySpecsDir);
                    var result = DriftVerifier.VerifyRepository(bundle, verifyRepoRoot);

                    if (!result.IsClean)
                    {
                        ctx.Error.WriteLine($"DRIFT DETECTED: {result.Mismatches.Count} mismatch(es) found against Linux {bundle.Spec.Provenance.KernelVersion} specs:");
                        foreach (var mismatch in result.Mismatches)
                        {
                            ctx.Error.WriteLine(
                                $"  [{mismatch.Architecture}] {mismatch.Symbol}: expected={mismatch.Expected}, actual={mismatch.Actual} ({mismatch.Message})");
                        }

                        return ValueTask.FromResult(1);
                    }

                    ctx.Out.WriteLine(
                        $"OK: Zero syscall drift against Linux {bundle.Spec.Provenance.KernelVersion} " +
                        $"(C# X64={result.CheckedCSharpX64Count}, C# Arm64={result.CheckedCSharpArm64Count}, " +
                        $"Native x86_64={result.CheckedNativeX64Count}, Native aarch64={result.CheckedNativeArm64Count}).");
                    return ValueTask.FromResult(0);
                }
            },
            new Command("export-json", "Export the merged multi-arch Linux syscall table as a normalized JSON specification")
            {
                new CommandUsage(),
                _,
                { "specs=", "Directory containing uapi-spec.json and pinned .tbl syscall tables {DIR}", v => exportSpecsDir = v },
                { "out=", "Destination JSON file path {FILE}", v => exportOutFile = v },
                new HelpOption(),
                (ctx, _) =>
                {
                    if (string.IsNullOrWhiteSpace(exportSpecsDir))
                    {
                        ctx.Error.WriteLine("ERROR: --specs <dir> is required.");
                        return ValueTask.FromResult(1);
                    }

                    if (string.IsNullOrWhiteSpace(exportOutFile))
                    {
                        ctx.Error.WriteLine("ERROR: --out <file> is required.");
                        return ValueTask.FromResult(1);
                    }

                    var bundle = UapiSpecLoader.LoadBundle(exportSpecsDir);
                    var merged = MergedSyscallExporter.BuildMergedSpec(bundle);
                    string json = MergedSyscallExporter.SerializeMergedSpec(merged);
                    MergedSyscallExporter.WriteDeterministicUtf8(exportOutFile, json);

                    ctx.Out.WriteLine(
                        $"Exported {merged.Counts.TotalUnique} merged Linux {merged.KernelVersion} syscalls " +
                        $"(x86_64={merged.Counts.X86_64}, aarch64={merged.Counts.AArch64}) to '{exportOutFile}'.");
                    return ValueTask.FromResult(0);
                }
            },
        };

        return app;
    }

    // Reset before parsing, including runs that stop at --help or a parse error. Resetting only
    // in the command actions leaves stale path options behind when a CommandApp is reused.
    private sealed class CodeGenCommandApp(Action resetOptions) : CommandApp("xenoatom-melody-linux-codegen")
    {
        public override async ValueTask<int> RunAsync(IEnumerable<string> arguments, CommandRunConfig? runConfig = null)
        {
            resetOptions();
            try
            {
                return await base.RunAsync(arguments, runConfig).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or InvalidOperationException or
                                           UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                (runConfig?.Error ?? Console.Error).WriteLine($"ERROR: {ex.Message}");
                return 1;
            }
        }
    }
}
