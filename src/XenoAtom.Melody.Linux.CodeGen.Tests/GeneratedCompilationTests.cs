using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class GeneratedCompilationTests
{
    [TestMethod]
    public async Task GeneratedCSharp_ReplacesExistingBindingsAndCompilesWithWarningsAsErrors()
    {
        string root = RepositoryPaths.GetRepositoryRoot();
        string output = Path.Combine(root, "src", "XenoAtom.Melody.Linux.CodeGen.Tests", "obj", $"compile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
            MergedSyscallExporter.WriteDeterministicUtf8(Path.Combine(output, "SyscallNumbers.g.cs"), CSharpSyscallEmitter.Emit(bundle));
            var checks = new StringBuilder("using XenoAtom.Melody.Linux;\n");
            foreach (var syscall in bundle.Spec.Syscalls)
            {
                foreach (var (architecture, table) in new[] { ("X64", bundle.X86_64Table), ("Arm64", bundle.AArch64Table) })
                {
                    string call = $"SyscallNumbers.GetNumber(LinuxSyscallId.{syscall.CSharpName}, LinuxArchitecture.{architecture})";
                    checks.AppendLine(syscall.IsDefinedOn(table.Architecture)
                        ? $"if ({call} != {table.ByName[syscall.Name].Number}) return 1;"
                        : $"try {{ {call}; return 2; }} catch (ArgumentOutOfRangeException) {{}}");
                }
            }
            checks.AppendLine("try { SyscallNumbers.GetNumber((LinuxSyscallId)(-1), LinuxArchitecture.X64); return 3; } catch (ArgumentOutOfRangeException) {}");
            checks.AppendLine("try { SyscallNumbers.GetNumber(LinuxSyscallId.Read, LinuxArchitecture.Unknown); return 4; } catch (PlatformNotSupportedException) {}");
            checks.AppendLine("return 0;");
            File.WriteAllText(Path.Combine(output, "Checks.cs"), checks.ToString());
            string library = Path.Combine(root, "src", "XenoAtom.Melody.Linux").Replace('\\', '/');
            new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup",
                    new XElement("TargetFramework", "net11.0"),
                    new XElement("OutputType", "Exe"),
                    new XElement("EnableDefaultCompileItems", "false"),
                    new XElement("ImplicitUsings", "enable"),
                    new XElement("Nullable", "enable"),
                    new XElement("AllowUnsafeBlocks", "true"),
                    new XElement("IsAotCompatible", "true"),
                    new XElement("GenerateDocumentationFile", "true"),
                    new XElement("JsonSerializerIsReflectionEnabledByDefault", "false")),
                new XElement("ItemGroup",
                    new XElement("Compile", new XAttribute("Include", $"{library}/**/*.cs"),
                        new XAttribute("Exclude", $"{library}/SyscallNumbers.g.cs;{library}/bin/**/*.cs;{library}/obj/**/*.cs")),
                    new XElement("Compile", new XAttribute("Include", "SyscallNumbers.g.cs;Checks.cs")))))
                .Save(Path.Combine(output, "GeneratedCheck.csproj"));

            var build = await RunDotnet(output, "build", "GeneratedCheck.csproj", "-c", "Release", "-warnaserror", "-v:q");
            Assert.AreEqual(0, build.ExitCode, build.Output);
            var run = await RunDotnet(output, Path.Combine(output, "bin", "Release", "net11.0", "GeneratedCheck.dll"));
            Assert.AreEqual(0, run.ExitCode, run.Output);
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [TestMethod]
    public void GeneratedNativeHeaders_PreserveAllExistingAssemblyAndLayouts()
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
        foreach (var (file, generated) in new[]
        {
            ("arch_x86_64.g.h", NativeHeaderEmitter.EmitX86_64(bundle)),
            ("arch_aarch64.g.h", NativeHeaderEmitter.EmitAArch64(bundle)),
        })
        {
            string existing = File.ReadAllText(Path.Combine(RepositoryPaths.GetRepositoryRoot(), "src", "native", "xenoatom_melody_linux", file));
            const string start = "struct xl_kernel_sigaction";
            Assert.AreEqual(existing[existing.IndexOf(start, StringComparison.Ordinal)..].ReplaceLineEndings("\n").Trim(),
                generated[generated.IndexOf(start, StringComparison.Ordinal)..].Trim(), file);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunDotnet(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout + await stderr);
    }
}
