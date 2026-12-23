namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class DriftRegressionTests
{
    private static DriftVerificationResult Verify(Func<string, string>? csChange = null, Func<string, string>? headerChange = null)
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
        string cs = CSharpSyscallEmitter.Emit(bundle);
        string header = NativeHeaderEmitter.EmitX86_64(bundle);
        return DriftVerifier.VerifyContent(bundle, csChange?.Invoke(cs) ?? cs, "SyscallNumbers.cs",
            headerChange?.Invoke(header) ?? header, "x64.h", NativeHeaderEmitter.EmitAArch64(bundle), "arm64.h");
    }

    [TestMethod]
    [DataRow("hex-extra")]
    [DataRow("negative-extra")]
    [DataRow("overflow")]
    [DataRow("duplicate-arm")]
    [DataRow("extra-arm")]
    [DataRow("commented-class")]
    [DataRow("missing-class")]
    [DataRow("empty-class")]
    [DataRow("missing-method")]
    [DataRow("empty-method")]
    [DataRow("trailing-brace")]
    [DataRow("unclosed-comment")]
    [DataRow("unclosed-string")]
    [DataRow("conditional-code")]
    [DataRow("wrong-dispatch")]
    [DataRow("early-return")]
    [DataRow("wrong-default")]
    [DataRow("other-arch-const")]
    [DataRow("other-arch-arm")]
    [DataRow("identifier-as-number")]
    [DataRow("enum-order")]
    public void Verifier_DoesNotSilentlySkipChangedSource(string mutation)
    {
        var result = Verify(cs => mutation switch
        {
            "hex-extra" => cs.Replace("public const int Read = 0;", "public const int Read = 0;\npublic const int Extra = 0x10;"),
            "negative-extra" => cs.Replace("public const int Read = 0;", "public const int Read = 0;\npublic const int Extra = -1;"),
            "overflow" => cs.Replace("public const int Read = 0;", "public const int Read = 99999999999999999999;"),
            "duplicate-arm" => cs.Replace("LinuxSyscallId.Read => X64.Read,", "LinuxSyscallId.Read => X64.Write,\nLinuxSyscallId.Read => X64.Read,"),
            "extra-arm" => cs.Replace("LinuxSyscallId.Read => X64.Read,", "LinuxSyscallId.Read => X64.Read,\nLinuxSyscallId.Extra => X64.Read,"),
            "commented-class" => cs.Replace("    public static class X64", "/*    public static class X64").Replace("    public static class Arm64", "*/    public static class Arm64"),
            "missing-class" => cs.Replace("class X64", "class Other"),
            "empty-class" => cs.Replace("public static class X64", "public static class X64 {}\npublic static class Other"),
            "missing-method" => cs.Replace("private static int GetX64(", "private static int Other("),
            "empty-method" => cs.Replace("private static int GetX64(", "private static int GetX64(LinuxSyscallId syscall) { return 0; }\nprivate static int Other("),
            "trailing-brace" => cs + "\n}",
            "unclosed-comment" => cs + "\n/*",
            "unclosed-string" => cs + "\n\"unfinished",
            "conditional-code" => "#if false\n" + cs + "\n#endif",
            "wrong-dispatch" => cs.Replace("LinuxArchitecture.X64 => GetX64(syscall)", "LinuxArchitecture.X64 => GetArm64(syscall)"),
            "early-return" => cs.Replace("GetX64(LinuxSyscallId syscall) => syscall switch", "GetX64(LinuxSyscallId syscall) { return 0; }\nprivate static int Other(LinuxSyscallId syscall) => syscall switch"),
            "wrong-default" => cs.Replace("_ => throw new ArgumentOutOfRangeException(nameof(syscall), syscall, \"Unknown Linux syscall identifier for this architecture.\"),", "_ => X64.Read,"),
            "other-arch-const" => cs.Replace("public static class Arm64\n    {", "public static class Arm64\n    {\npublic const int Iopl = 172;"),
            "other-arch-arm" => cs.Replace("LinuxSyscallId.Read => Arm64.Read,", "LinuxSyscallId.Read => Arm64.Read,\nLinuxSyscallId.Iopl => Arm64.Read,"),
            "identifier-as-number" => cs.Replace("public const int Read = 0;", "public const int Read = _0;"),
            "enum-order" => cs.Replace("    Read,", "    Temporary,").Replace("    Write,", "    Read,").Replace("    Temporary,", "    Write,"),
            _ => throw new InvalidOperationException(),
        });
        Assert.IsFalse(result.IsClean, mutation);
    }

    [TestMethod]
    public void Verifier_AcceptsFormattingCommentsAndEquivalentIntegerLiterals()
    {
        var result = Verify(
            cs => cs.Replace("public const int OpenAt2 = 437;", "public /* } { */ const int OpenAt2 = (0x1B5);")
                .Replace("LinuxSyscallId.Read => X64.Read,", "LinuxSyscallId.Read /* } */ => X64.Read,")
                .Replace("public static class X64\n    {", "public static class X64 {"),
            h => h.Replace("#define XL_SYS_read", "#  define XL_SYS_read")
                .Replace("#define XL_SYS_clone3", "#\tdefine XL_SYS_clone3")
                .Replace("#ifndef ", "#  ifndef\t"));
        Assert.IsTrue(result.IsClean, string.Join("\n", result.Mismatches.Select(m => m.Message)));
    }

    [TestMethod]
    public void Verifier_AcceptsBlockBodiedSwitchExpression()
    {
        var result = Verify(cs => cs
            .Replace("GetX64(LinuxSyscallId syscall) => syscall switch", "GetX64(LinuxSyscallId syscall) { return syscall switch")
            .Replace("    private static int GetArm64", "    }\n    private static int GetArm64"));
        Assert.IsTrue(result.IsClean, string.Join("\n", result.Mismatches.Select(m => m.Message)));
    }

    [TestMethod]
    public void Verifier_AcceptsBlockBodiedSwitchStatement()
    {
        var result = Verify(cs =>
        {
            int start = cs.IndexOf("    private static int GetX64(", StringComparison.Ordinal);
            int end = cs.IndexOf("    private static int GetArm64(", start, StringComparison.Ordinal);
            var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
            string method = "    private static int GetX64(LinuxSyscallId syscall) { switch (syscall) {\n" +
                string.Join("\n", bundle.Spec.Syscalls.Select(s => $"case LinuxSyscallId.{s.CSharpName}: return X64.{s.CSharpName};")) +
                "\ndefault: throw new ArgumentOutOfRangeException(nameof(syscall)); } }\n";
            return cs[..start] + method + cs[end..];
        });
        Assert.IsTrue(result.IsClean, string.Join("\n", result.Mismatches.Select(m => m.Message)));
    }

    [TestMethod]
    public void Verifier_AcceptsNativeIntegerAndCommentFormatting()
    {
        var result = Verify(headerChange: header => header
            .Replace("XL_SYS_clone3                 435", "XL_SYS_clone3 /* note */ (0x1B3UL)")
            .Replace("XL_SYS_write                  1", "XL_SYS_write \\\n (01U)")
            .Replace("XL_SYS_read                   0", "XL_SYS_read (0) /* { */"));
        Assert.IsTrue(result.IsClean, string.Join("\n", result.Mismatches.Select(m => m.Message)));
    }

    [TestMethod]
    [DataRow("# define XL_SYS_extra 999")]
    [DataRow("#define XL_SYS_extra -1")]
    [DataRow("#define XL_SYS_extra 0x10")]
    [DataRow("#define XL_SYS_extra 9999999999999999999999")]
    [DataRow("#undef XL_SYS_read")]
    [DataRow("/*")]
    [DataRow("#if 0\n#define XL_SYS_extra 9\n#endif")]
    [DataRow("#endif")]
    [DataRow("#include \"overrides.h\"")]
    public void Verifier_RejectsNativeDriftWithoutThrowing(string addition)
    {
        var result = Verify(headerChange: h => h.Replace("#endif", addition + "\n#endif", StringComparison.Ordinal));
        Assert.IsFalse(result.IsClean);
    }

    [TestMethod]
    public void Verifier_RejectsAnAlreadyDefinedHeaderGuard()
    {
        var result = Verify(headerChange: header => "#define XENOATOM_MELODY_LINUX_ARCH_X86_64_H\n" + header);
        Assert.IsFalse(result.IsClean);
    }
}
