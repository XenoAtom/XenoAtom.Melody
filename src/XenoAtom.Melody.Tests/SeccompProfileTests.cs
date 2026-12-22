// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.CodeGen;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class SeccompProfileTests
{
    /// <summary>
    /// The syscalls that were reviewed and that a confined component may call. Before you add one, find what it reaches that
    /// Landlock, the cgroup, the namespaces or the missing capabilities do not already restrict. If an application has no use
    /// for it, deny it in <see cref="SeccompProfiles"/> instead.
    /// </summary>
    private const string AllowedSyscalls = """
        _sysctl accept accept4 access adjtimex afs_syscall alarm arch_prctl bind brk cachestat capget chdir chmod chown clock_adjtime
        clock_getres clock_gettime clock_nanosleep clone close close_range connect copy_file_range creat create_module dup dup2 dup3
        epoll_create epoll_create1 epoll_ctl epoll_ctl_old epoll_pwait epoll_pwait2 epoll_wait epoll_wait_old eventfd eventfd2 execve
        execveat exit exit_group faccessat faccessat2 fadvise64 fallocate fanotify_mark fchdir fchmod fchmodat fchmodat2 fchown fchownat
        fcntl fdatasync fgetxattr file_getattr file_setattr flistxattr flock fork fremovexattr fsetxattr fstat fstatfs fsync ftruncate
        futex futex_requeue futex_wait futex_waitv futex_wake futimesat get_kernel_syms get_mempolicy get_robust_list get_thread_area
        getcpu getcwd getdents getdents64 getegid geteuid getgid getgroups getitimer getpeername getpgid getpgrp getpid getpmsg getppid
        getpriority getrandom getresgid getresuid getrlimit getrusage getsid getsockname getsockopt gettid gettimeofday getuid getxattr
        getxattrat inotify_add_watch inotify_init inotify_init1 inotify_rm_watch io_cancel io_destroy io_getevents io_pgetevents io_setup
        io_submit ioctl ioprio_get ioprio_set kill landlock_add_rule landlock_create_ruleset landlock_restrict_self lchown lgetxattr link
        linkat listen listmount listxattr listxattrat llistxattr lookup_dcookie lremovexattr lseek lsetxattr lsm_get_self_attr
        lsm_list_modules lstat madvise map_shadow_stack mbind membarrier memfd_create memfd_secret mincore mkdir mkdirat mknod mknodat
        mlock mlock2 mlockall mmap mprotect mq_getsetattr mq_notify mq_open mq_timedreceive mq_timedsend mq_unlink mremap mseal msgctl
        msgget msgrcv msgsnd msync munlock munlockall munmap name_to_handle_at nanosleep newfstatat nfsservctl open openat openat2 pause
        pidfd_open pidfd_send_signal pipe pipe2 pkey_alloc pkey_free pkey_mprotect poll ppoll prctl pread64 preadv preadv2 prlimit64
        pselect6 putpmsg pwrite64 pwritev pwritev2 query_module read readahead readlink readlinkat readv recvfrom recvmmsg recvmsg
        remap_file_pages removexattr removexattrat rename renameat renameat2 restart_syscall rmdir rseq rseq_slice_yield rt_sigaction
        rt_sigpending rt_sigprocmask rt_sigqueueinfo rt_sigreturn rt_sigsuspend rt_sigtimedwait rt_tgsigqueueinfo sched_get_priority_max
        sched_get_priority_min sched_getaffinity sched_getattr sched_getparam sched_getscheduler sched_rr_get_interval sched_setaffinity
        sched_setattr sched_setparam sched_setscheduler sched_yield seccomp security select semctl semget semop semtimedop sendfile
        sendmmsg sendmsg sendto set_mempolicy set_mempolicy_home_node set_robust_list set_thread_area set_tid_address setfsgid setfsuid
        setgid setgroups setitimer setpgid setpriority setregid setresgid setresuid setreuid setrlimit setsid setsockopt setuid setxattr
        setxattrat shmat shmctl shmdt shmget shutdown sigaltstack signalfd signalfd4 socket socketpair splice stat statfs statmount statx
        symlink symlinkat sync sync_file_range syncfs sysfs sysinfo tee tgkill time timer_create timer_delete timer_getoverrun
        timer_gettime timer_settime timerfd_create timerfd_gettime timerfd_settime times tkill truncate tuxcall umask uname unlink
        unlinkat uprobe uretprobe uselib ustat utime utimensat utimes vfork vmsplice vserver wait4 waitid write writev
        """;

    private static readonly uint Denied = Seccomp.ReturnErrno(LinuxError.OperationNotPermitted);
    private static readonly uint NotImplemented = Seccomp.ReturnErrno(LinuxError.FunctionNotImplemented);

    [TestMethod]
    public void EverySyscallOfThePinnedTablesIsClassified()
    {
        LoadedUapiBundle bundle = UapiSpecLoader.LoadBundle(Path.Combine(AppContext.BaseDirectory, "Specs"));
        var allowed = AllowedSyscalls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach ((LinuxArchitecture architecture, SyscallTable table) in new[]
        {
            (LinuxArchitecture.X64, bundle.X86_64Table),
            (LinuxArchitecture.Arm64, bundle.AArch64Table),
        })
        {
            // The ceiling of the profile follows the tables: above it, every syscall fails with ENOSYS
            Assert.AreEqual(table.Entries[^1].Number, SyscallNumbers.GetNumber(SeccompProfiles.NewestClassifiedSyscall, architecture),
                $"The {table.Architecture} table has newer syscalls: classify them, then update {nameof(SeccompProfiles.NewestClassifiedSyscall)}.");

            foreach (SyscallTableEntry entry in table.Entries)
            {
                known.Add(entry.Name);
                uint action = Evaluate(architecture, (uint)entry.Number);
                uint expected = allowed.Contains(entry.Name) ? (uint)SeccompReturn.Allow
                    : entry.Name == "clone3" ? NotImplemented
                    : Denied;
                if (action != expected)
                {
                    errors.Add($"{table.Architecture} {entry.Name} ({entry.Number}): the profile returns 0x{action:X}, expected 0x{expected:X}");
                }
            }
        }

        Assert.AreEqual(0, errors.Count, $"Syscalls that are neither denied nor reviewed as allowed:\n{string.Join('\n', errors)}");
        Assert.AreEqual("", string.Join(' ', allowed.Except(known)), "Allowed syscalls that are in no table.");
    }

    [TestMethod]
    [DataRow(LinuxArchitecture.X64)]
    [DataRow(LinuxArchitecture.Arm64)]
    public void ThreadsAreAllowedButNotNamespacesNorUnknownSyscalls(LinuxArchitecture architecture)
    {
        uint clone = (uint)SyscallNumbers.GetNumber(LinuxSyscallId.Clone, architecture);
        Assert.AreEqual((uint)SeccompReturn.Allow, Evaluate(architecture, clone, 0x00010100)); // CLONE_THREAD | CLONE_VM
        foreach (CloneFlagsUnderTest flag in Enum.GetValues<CloneFlagsUnderTest>())
        {
            Assert.AreEqual(Denied, Evaluate(architecture, clone, (uint)flag), flag.ToString());
        }

        uint newest = (uint)SyscallNumbers.GetNumber(SeccompProfiles.NewestClassifiedSyscall, architecture);
        Assert.AreEqual(NotImplemented, Evaluate(architecture, newest + 1));
        Assert.AreEqual(NotImplemented, Evaluate(architecture, 0x3FFFFFFF));
        Assert.AreEqual((uint)SeccompReturn.KillProcess, Evaluate(architecture, 0, auditArch: 0));
        if (architecture == LinuxArchitecture.X64)
        {
            Assert.AreEqual((uint)SeccompReturn.KillProcess, Evaluate(architecture, 0x40000000)); // x32
        }
    }

    /// <summary>The <c>CLONE_NEW*</c> flags of <c>include/uapi/linux/sched.h</c> that <c>clone</c> accepts.</summary>
    private enum CloneFlagsUnderTest : uint
    {
        NewNs = 0x00020000,
        NewCgroup = 0x02000000,
        NewUts = 0x04000000,
        NewIpc = 0x08000000,
        NewUser = 0x10000000,
        NewPid = 0x20000000,
        NewNet = 0x40000000,
    }

    /// <summary>Runs the filter of the confined profile for one syscall and returns its action.</summary>
    private static uint Evaluate(LinuxArchitecture architecture, uint nr, uint firstArgument = 0, uint? auditArch = null)
    {
        uint arch = auditArch ?? (uint)(architecture == LinuxArchitecture.X64 ? SeccompAuditArch.X64 : SeccompAuditArch.Arm64);
        ReadOnlySpan<SockFilter> instructions = SeccompProfiles.BuildConfinedProfile(architecture).Instructions;
        uint accumulator = 0;
        for (int pc = 0; pc < instructions.Length; pc++)
        {
            SockFilter instruction = instructions[pc];
            switch (instruction.Code)
            {
                case 0x20: accumulator = instruction.K switch { 0 => nr, 4 => arch, 16 => firstArgument, _ => 0 }; break;
                case 0x15: pc += accumulator == instruction.K ? instruction.Jt : instruction.Jf; break;
                case 0x25: pc += accumulator > instruction.K ? instruction.Jt : instruction.Jf; break;
                case 0x35: pc += accumulator >= instruction.K ? instruction.Jt : instruction.Jf; break;
                case 0x45: pc += (accumulator & instruction.K) != 0 ? instruction.Jt : instruction.Jf; break;
                case 0x06: return instruction.K;
                default: Assert.Fail($"Unexpected BPF opcode 0x{instruction.Code:X}."); break;
            }
        }

        throw new InvalidOperationException("Filter did not return.");
    }
}
