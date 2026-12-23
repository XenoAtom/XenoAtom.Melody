namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class RepositoryDriftTests
{
    [TestMethod]
    public void LiveRepository_HasZeroSyscallDriftAcrossCSharpAndNativeHeaders()
    {
        string repoRoot = RepositoryPaths.GetRepositoryRoot();
        string specsDir = RepositoryPaths.GetSpecsDirectory();

        var bundle = UapiSpecLoader.LoadBundle(specsDir);
        var result = DriftVerifier.VerifyRepository(bundle, repoRoot);

        Assert.IsTrue(
            result.IsClean,
            "Syscall drift detected against pinned Linux .tbl tables:" + Environment.NewLine +
            string.Join(Environment.NewLine, result.Mismatches.Select(static m => $"  [{m.Architecture}] {m.Symbol}: expected={m.Expected}, actual={m.Actual} ({m.Message})")));

        Assert.AreEqual(156, result.CheckedCSharpX64Count);
        Assert.AreEqual(153, result.CheckedCSharpArm64Count);
        Assert.AreEqual(33, result.CheckedNativeX64Count);
        Assert.AreEqual(33, result.CheckedNativeArm64Count);
    }

    [TestMethod]
    public void LiveRepository_CheckedInGeneratedFilesMatchCodeGenOutputExactly()
    {
        string repoRoot = RepositoryPaths.GetRepositoryRoot();
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());

        var expected = new[]
        {
            (Path.Combine(repoRoot, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs"), CSharpSyscallEmitter.Emit(bundle)),
            (Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_x86_64.g.h"), NativeHeaderEmitter.EmitX86_64(bundle)),
            (Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_aarch64.g.h"), NativeHeaderEmitter.EmitAArch64(bundle)),
        };

        foreach (var (filePath, generated) in expected)
        {
            Assert.IsTrue(File.Exists(filePath), $"Missing checked-in generated file: '{filePath}'.");
            string actual = File.ReadAllText(filePath).ReplaceLineEndings("\n");
            Assert.AreEqual(generated, actual, $"Checked-in generated file '{filePath}' is out of sync with XenoAtom.Melody.Linux.CodeGen. Re-run 'generate --specs src/XenoAtom.Melody.Linux.CodeGen/Specs --repo .'.");
        }
    }

    [TestMethod]
    public async Task LiveRepository_CliVerifyCommand_ReturnsZero()
    {
        string repoRoot = RepositoryPaths.GetRepositoryRoot();
        string specsDir = RepositoryPaths.GetSpecsDirectory();

        var app = Program.BuildCommandApp();
        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();

        int exitCode = await app.RunAsync(
            ["verify", "--specs", specsDir, "--repo", repoRoot],
            new XenoAtom.CommandLine.CommandRunConfig { Out = outWriter, Error = errWriter });

        Assert.AreEqual(0, exitCode, errWriter.ToString());
        StringAssert.Contains(outWriter.ToString(), "Zero syscall drift");
    }

    [TestMethod]
    public void UapiSpec_CapturesArchSpecificOpenFlagsAndStructs()
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
        var flagsByName = bundle.Spec.OpenFlags.ToDictionary(static f => f.Name, StringComparer.Ordinal);

        Assert.AreEqual(0x10000UL, flagsByName["O_DIRECTORY"].X86_64);
        Assert.AreEqual(0x4000UL, flagsByName["O_DIRECTORY"].AArch64);
        Assert.AreEqual(0x20000UL, flagsByName["O_NOFOLLOW"].X86_64);
        Assert.AreEqual(0x8000UL, flagsByName["O_NOFOLLOW"].AArch64);
        Assert.AreEqual(0x4000UL, flagsByName["O_DIRECT"].X86_64);
        Assert.AreEqual(0x10000UL, flagsByName["O_DIRECT"].AArch64);
        Assert.AreEqual(0x8000UL, flagsByName["O_LARGEFILE"].X86_64);
        Assert.AreEqual(0x20000UL, flagsByName["O_LARGEFILE"].AArch64);
        Assert.AreEqual(0x410000UL, flagsByName["O_TMPFILE"].X86_64);
        Assert.AreEqual(0x404000UL, flagsByName["O_TMPFILE"].AArch64);

        var structsByName = bundle.Spec.Structs.ToDictionary(static s => s.Name, StringComparer.Ordinal);
        var epoll = structsByName["struct epoll_event"];
        Assert.AreEqual(12, epoll.X86_64.Size);
        Assert.AreEqual(1, epoll.X86_64.Alignment);
        Assert.AreEqual(16, epoll.AArch64.Size);
        Assert.AreEqual(8, epoll.AArch64.Alignment);

        var landlock = structsByName["struct landlock_ruleset_attr"];
        Assert.AreEqual(48, landlock.X86_64.Size);
        Assert.AreEqual(48, landlock.AArch64.Size);
    }

    [TestMethod]
    public void SocketLayouts_ReferenceKernelUserAbiRatherThanInternalMsghdr()
    {
        var structs = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory()).Spec.Structs;
        var message = structs.Single(s => s.CSharpType == "XenoAtom.Melody.Linux.Net.MsgHdr");
        Assert.AreEqual("struct user_msghdr", message.Name);
        Assert.AreEqual("linux/socket.h", message.Header);
        Assert.AreEqual(56, message.X86_64.Size);
        Assert.AreEqual(48, message.AArch64.FieldOffsets["msg_flags"]);
        Assert.AreEqual("linux/socket.h", structs.Single(s => s.Name == "struct ucred").Header);
        Assert.AreEqual("linux/socket.h", structs.Single(s => s.Name == "struct cmsghdr").Header);
    }

    [TestMethod]
    public void DriftVerifier_DetectsCSharpAndNativeNumberMismatches()
    {
        string repoRoot = RepositoryPaths.GetRepositoryRoot();
        string specsDir = RepositoryPaths.GetSpecsDirectory();
        var bundle = UapiSpecLoader.LoadBundle(specsDir);

        string cs = File.ReadAllText(Path.Combine(repoRoot, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs"));
        string x64H = File.ReadAllText(Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_x86_64.g.h"));
        string arm64H = File.ReadAllText(Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_aarch64.g.h"));

        // Introduce deliberate drift in C# X64, C# Arm64, and native headers
        string driftedCs = cs
            .Replace("public const int OpenAt2 = 437;", "public const int OpenAt2 = 999;", StringComparison.Ordinal)
            .Replace("LinuxSyscallId.Read => X64.Read,", "LinuxSyscallId.Read => X64.Write,", StringComparison.Ordinal);
        string driftedX64H = x64H.Replace("#define XL_SYS_clone3                 435", "#define XL_SYS_clone3                 434", StringComparison.Ordinal);
        string driftedArm64H = arm64H.Replace("#define XL_SYS_read                   63", "#define XL_SYS_read                   0", StringComparison.Ordinal);

        var result = DriftVerifier.VerifyContent(
            bundle,
            driftedCs,
            "SyscallNumbers.g.cs",
            driftedX64H,
            "arch_x86_64.g.h",
            driftedArm64H,
            "arch_aarch64.g.h");

        Assert.IsFalse(result.IsClean);
        Assert.IsGreaterThanOrEqualTo(5, result.Mismatches.Count);
        Assert.IsTrue(result.Mismatches.Any(static m => m.Symbol.Contains("X64.OpenAt2", StringComparison.Ordinal) && m.Expected == "437" && m.Actual == "999"));
        Assert.IsTrue(result.Mismatches.Any(static m => m.Symbol.Contains("Arm64.OpenAt2", StringComparison.Ordinal) && m.Expected == "437" && m.Actual == "999"));
        Assert.IsTrue(result.Mismatches.Any(static m => m.Symbol == "GetX64(Read)" && m.Actual == "X64.Write"));
        Assert.IsTrue(result.Mismatches.Any(static m => m.Architecture == "x86_64" && m.Symbol == "XL_SYS_clone3" && m.Expected == "435" && m.Actual == "434"));
        Assert.IsTrue(result.Mismatches.Any(static m => m.Architecture == "aarch64" && m.Symbol == "XL_SYS_read" && m.Expected == "63" && m.Actual == "0"));
    }

    [TestMethod]
    public async Task Cli_Verify_ReturnsNonZeroExitCodeOnDrift()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "xenoatom-melody-linux-drift-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(tempRoot, "src", "XenoAtom.Melody.Linux"));
        Directory.CreateDirectory(Path.Combine(tempRoot, "src", "native", "xenoatom_melody_linux"));

        try
        {
            string repoRoot = RepositoryPaths.GetRepositoryRoot();
            string specsDir = RepositoryPaths.GetSpecsDirectory();

            File.Copy(
                Path.Combine(repoRoot, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs"),
                Path.Combine(tempRoot, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs"));

            string x64H = File.ReadAllText(Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_x86_64.g.h"));
            File.WriteAllText(
                Path.Combine(tempRoot, "src", "native", "xenoatom_melody_linux", "arch_x86_64.g.h"),
                x64H.Replace("#define XL_SYS_write                  1", "#define XL_SYS_write                  2", StringComparison.Ordinal));

            File.Copy(
                Path.Combine(repoRoot, "src", "native", "xenoatom_melody_linux", "arch_aarch64.g.h"),
                Path.Combine(tempRoot, "src", "native", "xenoatom_melody_linux", "arch_aarch64.g.h"));

            var app = Program.BuildCommandApp();
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();

            int exitCode = await app.RunAsync(
                ["verify", "--specs", specsDir, "--repo", tempRoot],
                new XenoAtom.CommandLine.CommandRunConfig { Out = outWriter, Error = errWriter });

            Assert.AreEqual(1, exitCode);
            StringAssert.Contains(errWriter.ToString(), "DRIFT DETECTED");
            StringAssert.Contains(errWriter.ToString(), "XL_SYS_write");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}

internal static class RepositoryPaths
{
    public static string GetRepositoryRoot()
    {
        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "src", "XenoAtom.Melody.Linux", "SyscallNumbers.g.cs")) &&
                Directory.Exists(Path.Combine(current, "src", "XenoAtom.Melody.Linux.CodeGen", "Specs")))
            {
                return current;
            }

            current = Path.GetDirectoryName(current);
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing src/XenoAtom.Melody.Linux.CodeGen/Specs.");
    }

    public static string GetSpecsDirectory() =>
        Path.Combine(GetRepositoryRoot(), "src", "XenoAtom.Melody.Linux.CodeGen", "Specs");
}
