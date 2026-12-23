namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class SyscallTableParserTests
{
    [TestMethod]
    public void Parse_HandlesCommentsBlankLinesCrlfAndColumnVariants()
    {
        const string tbl =
            "# SPDX-License-Identifier: GPL-2.0 WITH Linux-syscall-note\r\n" +
            "\r\n" +
            "231\tcommon\texit_group\tsys_exit_group\t-\tnoreturn\r\n" +
            "0\tcommon\tread\tsys_read # trailing comment\r\n" +
            "134\t64\tuselib\r\n" +
            "45\t64\trecvfrom\tsys_recvfrom\tcompat_sys_recvfrom\r\n";

        var table = SyscallTableParser.Parse(tbl, "x86_64", SyscallTableParser.X86_64Abis, "test.tbl");

        Assert.AreEqual(4, table.Entries.Count);
        // Deterministically sorted ascending by number
        Assert.AreEqual(0, table.Entries[0].Number);
        Assert.AreEqual("read", table.Entries[0].Name);
        Assert.AreEqual("sys_read", table.Entries[0].EntryPoint);
        Assert.IsNull(table.Entries[0].CompatEntryPoint);
        Assert.IsFalse(table.Entries[0].NoReturn);

        Assert.AreEqual(45, table.Entries[1].Number);
        Assert.AreEqual("compat_sys_recvfrom", table.Entries[1].CompatEntryPoint);

        Assert.AreEqual(134, table.Entries[2].Number);
        Assert.AreEqual("uselib", table.Entries[2].Name);
        Assert.IsNull(table.Entries[2].EntryPoint);

        Assert.AreEqual(231, table.Entries[3].Number);
        Assert.AreEqual("exit_group", table.Entries[3].Name);
        Assert.IsNull(table.Entries[3].CompatEntryPoint);
        Assert.IsTrue(table.Entries[3].NoReturn);
    }

    [TestMethod]
    public void Parse_FiltersX32OnX86_64()
    {
        const string tbl = """
            0	common	read		sys_read
            13	64	rt_sigaction	sys_rt_sigaction
            512	x32	rt_sigaction	compat_sys_rt_sigaction
            545	x32	execveat	compat_sys_execveat
            """;

        var table = SyscallTableParser.Parse(tbl, "x86_64", SyscallTableParser.X86_64Abis, "syscall_64.tbl");

        Assert.AreEqual(2, table.Entries.Count);
        Assert.IsTrue(table.ByName.ContainsKey("read"));
        Assert.AreEqual(13, table.ByName["rt_sigaction"].Number);
        Assert.IsFalse(table.ByNumber.ContainsKey(512));
        Assert.IsFalse(table.ByName.ContainsKey("execveat"));
    }

    [TestMethod]
    public void Parse_FiltersGenericTableForAArch64Abis()
    {
        const string tbl = """
            25	32	fcntl64		sys_fcntl64		compat_sys_fcntl64
            25	64	fcntl		sys_fcntl
            38	renameat renameat	sys_renameat
            79	stat64	fstatat64	sys_fstatat64
            79	64	newfstatat	sys_newfstatat
            86	time32	timerfd_settime	sys_timerfd_settime32
            86	64	timerfd_settime	sys_timerfd_settime
            163	rlimit	getrlimit	sys_getrlimit
            244	riscv	riscv_hwprobe	sys_riscv_hwprobe
            403	32	clock_gettime64	sys_clock_gettime
            447	memfd_secret memfd_secret sys_memfd_secret
            """;

        var table = SyscallTableParser.Parse(tbl, "aarch64", SyscallTableParser.AArch64Abis, "syscall_generic.tbl");

        Assert.AreEqual(6, table.Entries.Count);
        Assert.AreEqual(25, table.ByName["fcntl"].Number);
        Assert.AreEqual(38, table.ByName["renameat"].Number);
        Assert.AreEqual(79, table.ByName["newfstatat"].Number);
        Assert.AreEqual(86, table.ByName["timerfd_settime"].Number);
        Assert.AreEqual(163, table.ByName["getrlimit"].Number);
        Assert.AreEqual(447, table.ByName["memfd_secret"].Number);

        Assert.IsFalse(table.ByName.ContainsKey("fcntl64"));
        Assert.IsFalse(table.ByName.ContainsKey("fstatat64"));
        Assert.IsFalse(table.ByName.ContainsKey("riscv_hwprobe"));
        Assert.IsFalse(table.ByName.ContainsKey("clock_gettime64"));
    }

    [TestMethod]
    public void Parse_RejectsDuplicateNumberInFilteredAbis()
    {
        const string tbl = """
            10	common	foo	sys_foo
            10	64	bar	sys_bar
            """;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            SyscallTableParser.Parse(tbl, "x86_64", SyscallTableParser.X86_64Abis, "dup_num.tbl"));
    }

    [TestMethod]
    public void Parse_RejectsDuplicateNameInFilteredAbis()
    {
        const string tbl = """
            10	common	read	sys_read
            11	64	read	sys_read
            """;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            SyscallTableParser.Parse(tbl, "x86_64", SyscallTableParser.X86_64Abis, "dup_name.tbl"));
    }

    [TestMethod]
    public void Parse_RejectsDuplicateNumberWithinUnselectedAbi()
    {
        const string tbl = """
            512	x32	foo	compat_sys_foo
            512	x32	bar	compat_sys_bar
            """;

        Assert.ThrowsExactly<InvalidDataException>(() =>
            SyscallTableParser.Parse(tbl, "x86_64", SyscallTableParser.X86_64Abis, "dup_x32.tbl"));
    }

    [TestMethod]
    [DataRow("0 common")]
    [DataRow("-1 common read sys_read")]
    [DataRow("abc common read sys_read")]
    [DataRow("0 common 123invalid sys_read")]
    [DataRow("0 common read sys_read - invalidflag")]
    [DataRow("0 common read sys_read - noreturn extra")]
    public void Parse_RejectsMalformedLines(string malformedLine)
    {
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SyscallTableParser.Parse(malformedLine, "x86_64", SyscallTableParser.X86_64Abis, "bad.tbl"));
    }

    [TestMethod]
    public void Parse_PinnedLinux73Tables_ContainExpectedModernSyscalls()
    {
        string specsDir = RepositoryPaths.GetSpecsDirectory();
        var x64 = SyscallTableParser.ParseFile(Path.Combine(specsDir, "syscall_64.tbl"), "x86_64", SyscallTableParser.X86_64Abis);
        var arm64 = SyscallTableParser.ParseFile(Path.Combine(specsDir, "syscall_generic.tbl"), "aarch64", SyscallTableParser.AArch64Abis);

        Assert.AreEqual(0, x64.ByName["read"].Number);
        Assert.AreEqual(63, arm64.ByName["read"].Number);
        Assert.AreEqual(435, x64.ByName["clone3"].Number);
        Assert.AreEqual(435, arm64.ByName["clone3"].Number);
        Assert.AreEqual(437, x64.ByName["openat2"].Number);
        Assert.AreEqual(437, arm64.ByName["openat2"].Number);
        Assert.AreEqual(446, x64.ByName["landlock_restrict_self"].Number);
        Assert.AreEqual(446, arm64.ByName["landlock_restrict_self"].Number);
        Assert.AreEqual(462, x64.ByName["mseal"].Number);
        Assert.AreEqual(462, arm64.ByName["mseal"].Number);
        Assert.AreEqual(467, x64.ByName["open_tree_attr"].Number);
        Assert.AreEqual(467, arm64.ByName["open_tree_attr"].Number);
        Assert.AreEqual(470, x64.ByName["listns"].Number);
        Assert.AreEqual(470, arm64.ByName["listns"].Number);
        Assert.AreEqual(472, x64.ByName["fchroot"].Number);
        Assert.AreEqual(472, arm64.ByName["fchroot"].Number);
        Assert.AreEqual(447, arm64.ByName["memfd_secret"].Number);
        Assert.IsFalse(x64.ByNumber.ContainsKey(512)); // x32 excluded
        Assert.IsFalse(arm64.ByName.ContainsKey("fcntl64")); // 32-bit excluded
    }
}
