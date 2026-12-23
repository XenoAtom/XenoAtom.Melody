using System.Text;
using System.Text.Json;

namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class CodeEmissionTests
{
    [TestMethod]
    public void Emitters_AreByteForByteDeterministicAndLfNormalized()
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());

        string cs1 = CSharpSyscallEmitter.Emit(bundle);
        string cs2 = CSharpSyscallEmitter.Emit(bundle);
        Assert.AreEqual(cs1, cs2);
        Assert.IsFalse(cs1.Contains('\r'), "Generated C# must use LF line endings.");

        string x64Header1 = NativeHeaderEmitter.EmitX86_64(bundle);
        string x64Header2 = NativeHeaderEmitter.EmitX86_64(bundle);
        Assert.AreEqual(x64Header1, x64Header2);
        Assert.IsFalse(x64Header1.Contains('\r'), "Generated x86_64 header must use LF line endings.");

        string arm64Header1 = NativeHeaderEmitter.EmitAArch64(bundle);
        string arm64Header2 = NativeHeaderEmitter.EmitAArch64(bundle);
        Assert.AreEqual(arm64Header1, arm64Header2);
        Assert.IsFalse(arm64Header1.Contains('\r'), "Generated aarch64 header must use LF line endings.");

        string merged1 = MergedSyscallExporter.SerializeMergedSpec(MergedSyscallExporter.BuildMergedSpec(bundle));
        string merged2 = MergedSyscallExporter.SerializeMergedSpec(MergedSyscallExporter.BuildMergedSpec(bundle));
        Assert.AreEqual(merged1, merged2);
        Assert.IsFalse(merged1.Contains('\r'), "Exported JSON must use LF line endings.");
    }

    [TestMethod]
    public void EmittedOutputs_PassDriftVerifierWithZeroMismatches()
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());

        string cs = CSharpSyscallEmitter.Emit(bundle);
        string x64Header = NativeHeaderEmitter.EmitX86_64(bundle);
        string arm64Header = NativeHeaderEmitter.EmitAArch64(bundle);

        var result = DriftVerifier.VerifyContent(
            bundle,
            cs,
            "SyscallNumbers.g.cs",
            x64Header,
            "arch_x86_64.g.h",
            arm64Header,
            "arch_aarch64.g.h");

        Assert.IsTrue(result.IsClean, string.Join(Environment.NewLine, result.Mismatches.Select(static m => m.Message)));
        Assert.AreEqual(bundle.Spec.Syscalls.Count(static s => s.IsDefinedOn("x86_64")), result.CheckedCSharpX64Count);
        Assert.AreEqual(bundle.Spec.Syscalls.Count(static s => s.IsDefinedOn("aarch64")), result.CheckedCSharpArm64Count);
        Assert.AreEqual(bundle.Spec.NativeShimSyscalls.Count, result.CheckedNativeX64Count);
        Assert.AreEqual(bundle.Spec.NativeShimSyscalls.Count, result.CheckedNativeArm64Count);
    }

    [TestMethod]
    public async Task Cli_GenerateAndExportJson_EmitExpectedArtifacts()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "xenoatom-melody-linux-codegen-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string specsDir = RepositoryPaths.GetSpecsDirectory();
            string genDir = Path.Combine(tempDir, "gen");
            string mergedJsonPath = Path.Combine(tempDir, "merged.json");

            var app = Program.BuildCommandApp();
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();

            int genExit = await app.RunAsync(["generate", "--specs", specsDir, "--out", genDir], new XenoAtom.CommandLine.CommandRunConfig { Out = outWriter, Error = errWriter });
            Assert.AreEqual(0, genExit, errWriter.ToString());

            string csPath = Path.Combine(genDir, "SyscallNumbers.g.cs");
            string x64Path = Path.Combine(genDir, "arch_x86_64.g.h");
            string arm64Path = Path.Combine(genDir, "arch_aarch64.g.h");
            string summaryPath = Path.Combine(genDir, "uapi-summary.json");

            Assert.IsTrue(File.Exists(csPath));
            Assert.IsTrue(File.Exists(x64Path));
            Assert.IsTrue(File.Exists(arm64Path));
            Assert.IsTrue(File.Exists(summaryPath));

            // Ensure UTF-8 without BOM
            byte[] csBytes = File.ReadAllBytes(csPath);
            Assert.IsFalse(csBytes.Length >= 3 && csBytes[0] == 0xEF && csBytes[1] == 0xBB && csBytes[2] == 0xBF);

            // Verify summary JSON content
            using (var doc = JsonDocument.Parse(File.ReadAllText(summaryPath, Encoding.UTF8)))
            {
                Assert.AreEqual("7.3", doc.RootElement.GetProperty("kernelVersion").GetString());
                Assert.AreEqual(156, doc.RootElement.GetProperty("managedSyscallCount").GetInt32());
                Assert.AreEqual(33, doc.RootElement.GetProperty("nativeShimSyscallCount").GetInt32());
                var hashes = doc.RootElement.GetProperty("generatedFilesSha256");
                Assert.AreEqual(64, hashes.GetProperty("SyscallNumbers.g.cs").GetString()!.Length);
                Assert.AreEqual(64, hashes.GetProperty("arch_x86_64.g.h").GetString()!.Length);
                Assert.AreEqual(64, hashes.GetProperty("arch_aarch64.g.h").GetString()!.Length);
            }

            // Test export-json
            int exportExit = await app.RunAsync(["export-json", "--specs", specsDir, "--out", mergedJsonPath], new XenoAtom.CommandLine.CommandRunConfig { Out = outWriter, Error = errWriter });
            Assert.AreEqual(0, exportExit, errWriter.ToString());
            Assert.IsTrue(File.Exists(mergedJsonPath));

            using (var doc = JsonDocument.Parse(File.ReadAllText(mergedJsonPath, Encoding.UTF8)))
            {
                Assert.AreEqual("7.3", doc.RootElement.GetProperty("kernelVersion").GetString());
                var syscalls = doc.RootElement.GetProperty("syscalls");
                Assert.IsGreaterThan(300, syscalls.GetArrayLength());

                // Verify openat2 entry in merged JSON
                var openat2 = syscalls.EnumerateArray().First(static e => e.GetProperty("name").GetString() == "openat2");
                Assert.AreEqual("OpenAt2", openat2.GetProperty("csharpName").GetString());
                Assert.AreEqual(437, openat2.GetProperty("x86_64").GetInt32());
                Assert.AreEqual(437, openat2.GetProperty("aarch64").GetInt32());
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [TestMethod]
    public void UapiSpecLoader_RejectsCorruptedIoctlEncoding()
    {
        string specPath = Path.Combine(RepositoryPaths.GetSpecsDirectory(), UapiSpecLoader.DefaultSpecFileName);
        string validJson = File.ReadAllText(specPath);
        string corruptedJson = validJson.Replace("1074291200", "1074291201", StringComparison.Ordinal);

        Assert.ThrowsExactly<InvalidDataException>(() =>
            UapiSpecLoader.ParseSpec(corruptedJson, "corrupted-uapi-spec.json"));
    }

    [TestMethod]
    public void UapiSpecLoader_ComputeIoc_MatchesKnownLinux612Encodings()
    {
        Assert.AreEqual(0x40086200u, UapiSpecLoader.ComputeIoc("Write", (byte)'b', 0, 8));
        Assert.AreEqual(0xC0086202u, UapiSpecLoader.ComputeIoc("ReadWrite", (byte)'b', 2, 8));
        Assert.AreEqual(0xC0406400u, UapiSpecLoader.ComputeIoc("ReadWrite", (byte)'d', 0, 64));
        Assert.AreEqual(0x80044501u, UapiSpecLoader.ComputeIoc("Read", (byte)'E', 1, 4));
    }
}
