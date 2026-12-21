namespace XenoAtom.Linux;

/// <summary>
/// Architecture-independent identifiers for Linux kernel system calls supported by <see cref="XenoAtom.Linux"/>.
/// </summary>
public enum LinuxSyscallId
{
    /// <summary><c>read</c></summary>
    Read,
    /// <summary><c>write</c></summary>
    Write,
    /// <summary><c>close</c></summary>
    Close,
    /// <summary><c>fstat</c></summary>
    Fstat,
    /// <summary><c>lseek</c></summary>
    LSeek,
    /// <summary><c>mmap</c></summary>
    Mmap,
    /// <summary><c>mprotect</c></summary>
    Mprotect,
    /// <summary><c>munmap</c></summary>
    Munmap,
    /// <summary><c>rt_sigaction</c></summary>
    RtSigAction,
    /// <summary><c>rt_sigprocmask</c></summary>
    RtSigProcMask,
    /// <summary><c>ioctl</c></summary>
    Ioctl,
    /// <summary><c>pread64</c></summary>
    PRead64,
    /// <summary><c>pwrite64</c></summary>
    PWrite64,
    /// <summary><c>readv</c></summary>
    ReadV,
    /// <summary><c>writev</c></summary>
    WriteV,
    /// <summary><c>pipe2</c></summary>
    Pipe2,
    /// <summary><c>dup3</c></summary>
    Dup3,
    /// <summary><c>getpid</c></summary>
    GetPid,
    /// <summary><c>getppid</c></summary>
    GetPPid,
    /// <summary><c>gettid</c></summary>
    GetTid,
    /// <summary><c>getuid</c></summary>
    GetUid,
    /// <summary><c>geteuid</c></summary>
    GetEuid,
    /// <summary><c>getgid</c></summary>
    GetGid,
    /// <summary><c>getegid</c></summary>
    GetEgid,
    /// <summary><c>setresuid</c></summary>
    SetResUid,
    /// <summary><c>setresgid</c></summary>
    SetResGid,
    /// <summary><c>setgroups</c></summary>
    SetGroups,
    /// <summary><c>setsid</c></summary>
    SetSid,
    /// <summary><c>socket</c></summary>
    Socket,
    /// <summary><c>connect</c></summary>
    Connect,
    /// <summary><c>accept4</c></summary>
    Accept4,
    /// <summary><c>sendto</c></summary>
    SendTo,
    /// <summary><c>recvfrom</c></summary>
    RecvFrom,
    /// <summary><c>sendmsg</c></summary>
    SendMsg,
    /// <summary><c>recvmsg</c></summary>
    RecvMsg,
    /// <summary><c>shutdown</c></summary>
    Shutdown,
    /// <summary><c>bind</c></summary>
    Bind,
    /// <summary><c>listen</c></summary>
    Listen,
    /// <summary><c>socketpair</c></summary>
    SocketPair,
    /// <summary><c>setsockopt</c></summary>
    SetSockOpt,
    /// <summary><c>getsockopt</c></summary>
    GetSockOpt,
    /// <summary><c>clone3</c></summary>
    Clone3,
    /// <summary><c>execveat</c></summary>
    ExecveAt,
    /// <summary><c>exit_group</c></summary>
    ExitGroup,
    /// <summary><c>waitid</c></summary>
    WaitId,
    /// <summary><c>kill</c></summary>
    Kill,
    /// <summary><c>uname</c></summary>
    Uname,
    /// <summary><c>fcntl</c></summary>
    Fcntl,
    /// <summary><c>fsync</c></summary>
    Fsync,
    /// <summary><c>fdatasync</c></summary>
    Fdatasync,
    /// <summary><c>syncfs</c></summary>
    SyncFs,
    /// <summary><c>ftruncate</c></summary>
    Ftruncate,
    /// <summary><c>getdents64</c></summary>
    GetDents64,
    /// <summary><c>chdir</c></summary>
    Chdir,
    /// <summary><c>fchdir</c></summary>
    Fchdir,
    /// <summary><c>openat</c></summary>
    OpenAt,
    /// <summary><c>renameat2</c></summary>
    RenameAt2,
    /// <summary><c>mkdirat</c></summary>
    MkdirAt,
    /// <summary><c>unlinkat</c></summary>
    UnlinkAt,
    /// <summary><c>symlinkat</c></summary>
    SymlinkAt,
    /// <summary><c>readlinkat</c></summary>
    ReadLinkAt,
    /// <summary><c>mount</c></summary>
    Mount,
    /// <summary><c>umount2</c></summary>
    Umount2,
    /// <summary><c>pivot_root</c></summary>
    PivotRoot,
    /// <summary><c>prctl</c></summary>
    Prctl,
    /// <summary><c>prlimit64</c></summary>
    PRLimit64,
    /// <summary><c>capget</c></summary>
    CapGet,
    /// <summary><c>capset</c></summary>
    CapSet,
    /// <summary><c>sysinfo</c></summary>
    SysInfo,
    /// <summary><c>reboot</c></summary>
    Reboot,
    /// <summary><c>unshare</c></summary>
    Unshare,
    /// <summary><c>setns</c></summary>
    SetNs,
    /// <summary><c>splice</c></summary>
    Splice,
    /// <summary><c>copy_file_range</c></summary>
    CopyFileRange,
    /// <summary><c>epoll_create1</c></summary>
    EpollCreate1,
    /// <summary><c>epoll_ctl</c></summary>
    EpollCtl,
    /// <summary><c>epoll_pwait2</c></summary>
    EpollPWait2,
    /// <summary><c>eventfd2</c></summary>
    EventFd2,
    /// <summary><c>timerfd_create</c></summary>
    TimerFdCreate,
    /// <summary><c>timerfd_settime</c></summary>
    TimerFdSetTime,
    /// <summary><c>timerfd_gettime</c></summary>
    TimerFdGetTime,
    /// <summary><c>signalfd4</c></summary>
    SignalFd4,
    /// <summary><c>memfd_create</c></summary>
    MemFdCreate,
    /// <summary><c>getrandom</c></summary>
    GetRandom,
    /// <summary><c>seccomp</c></summary>
    Seccomp,
    /// <summary><c>statx</c></summary>
    Statx,
    /// <summary><c>pidfd_send_signal</c></summary>
    PidFdSendSignal,
    /// <summary><c>io_uring_setup</c></summary>
    IoUringSetup,
    /// <summary><c>io_uring_enter</c></summary>
    IoUringEnter,
    /// <summary><c>io_uring_register</c></summary>
    IoUringRegister,
    /// <summary><c>open_tree</c></summary>
    OpenTree,
    /// <summary><c>move_mount</c></summary>
    MoveMount,
    /// <summary><c>fsopen</c></summary>
    FsOpen,
    /// <summary><c>fsconfig</c></summary>
    FsConfig,
    /// <summary><c>fsmount</c></summary>
    FsMount,
    /// <summary><c>pidfd_open</c></summary>
    PidFdOpen,
    /// <summary><c>close_range</c></summary>
    CloseRange,
    /// <summary><c>openat2</c></summary>
    OpenAt2,
    /// <summary><c>mount_setattr</c></summary>
    MountSetAttr,
    /// <summary><c>landlock_create_ruleset</c></summary>
    LandlockCreateRuleset,
    /// <summary><c>landlock_add_rule</c></summary>
    LandlockAddRule,
    /// <summary><c>landlock_restrict_self</c></summary>
    LandlockRestrictSelf,
    /// <summary><c>finit_module</c></summary>
    FinitModule,
    /// <summary><c>delete_module</c></summary>
    DeleteModule,
    /// <summary><c>fchmod</c></summary>
    Fchmod,
    /// <summary><c>fchown</c></summary>
    Fchown,
    /// <summary><c>fchmodat</c></summary>
    FchmodAt,
    /// <summary><c>fchmodat2</c></summary>
    FchmodAt2,
    /// <summary><c>fchownat</c></summary>
    FchownAt,
}

/// <summary>
/// Per-architecture Linux UAPI system call number tables for <c>x86_64</c> and <c>aarch64</c>.
/// </summary>
public static class SyscallNumbers
{
    /// <summary>
    /// Linux <c>x86_64</c> system call numbers (<c>asm/unistd_64.h</c>).
    /// </summary>
    public static class X64
    {
        /// <summary><c>__NR_read</c></summary>
        public const int Read = 0;
        /// <summary><c>__NR_write</c></summary>
        public const int Write = 1;
        /// <summary><c>__NR_close</c></summary>
        public const int Close = 3;
        /// <summary><c>__NR_fstat</c></summary>
        public const int Fstat = 5;
        /// <summary><c>__NR_lseek</c></summary>
        public const int LSeek = 8;
        /// <summary><c>__NR_mmap</c></summary>
        public const int Mmap = 9;
        /// <summary><c>__NR_mprotect</c></summary>
        public const int Mprotect = 10;
        /// <summary><c>__NR_munmap</c></summary>
        public const int Munmap = 11;
        /// <summary><c>__NR_rt_sigaction</c></summary>
        public const int RtSigAction = 13;
        /// <summary><c>__NR_rt_sigprocmask</c></summary>
        public const int RtSigProcMask = 14;
        /// <summary><c>__NR_ioctl</c></summary>
        public const int Ioctl = 16;
        /// <summary><c>__NR_pread64</c></summary>
        public const int PRead64 = 17;
        /// <summary><c>__NR_pwrite64</c></summary>
        public const int PWrite64 = 18;
        /// <summary><c>__NR_readv</c></summary>
        public const int ReadV = 19;
        /// <summary><c>__NR_writev</c></summary>
        public const int WriteV = 20;
        /// <summary><c>__NR_getpid</c></summary>
        public const int GetPid = 39;
        /// <summary><c>__NR_socket</c></summary>
        public const int Socket = 41;
        /// <summary><c>__NR_connect</c></summary>
        public const int Connect = 42;
        /// <summary><c>__NR_sendto</c></summary>
        public const int SendTo = 44;
        /// <summary><c>__NR_recvfrom</c></summary>
        public const int RecvFrom = 45;
        /// <summary><c>__NR_sendmsg</c></summary>
        public const int SendMsg = 46;
        /// <summary><c>__NR_recvmsg</c></summary>
        public const int RecvMsg = 47;
        /// <summary><c>__NR_shutdown</c></summary>
        public const int Shutdown = 48;
        /// <summary><c>__NR_bind</c></summary>
        public const int Bind = 49;
        /// <summary><c>__NR_listen</c></summary>
        public const int Listen = 50;
        /// <summary><c>__NR_socketpair</c></summary>
        public const int SocketPair = 53;
        /// <summary><c>__NR_setsockopt</c></summary>
        public const int SetSockOpt = 54;
        /// <summary><c>__NR_getsockopt</c></summary>
        public const int GetSockOpt = 55;
        /// <summary><c>__NR_kill</c></summary>
        public const int Kill = 62;
        /// <summary><c>__NR_uname</c></summary>
        public const int Uname = 63;
        /// <summary><c>__NR_fcntl</c></summary>
        public const int Fcntl = 72;
        /// <summary><c>__NR_fsync</c></summary>
        public const int Fsync = 74;
        /// <summary><c>__NR_fdatasync</c></summary>
        public const int Fdatasync = 75;
        /// <summary><c>__NR_ftruncate</c></summary>
        public const int Ftruncate = 77;
        /// <summary><c>__NR_chdir</c></summary>
        public const int Chdir = 80;
        /// <summary><c>__NR_fchdir</c></summary>
        public const int Fchdir = 81;
        /// <summary><c>__NR_fchmod</c></summary>
        public const int Fchmod = 91;
        /// <summary><c>__NR_fchown</c></summary>
        public const int Fchown = 93;
        /// <summary><c>__NR_sysinfo</c></summary>
        public const int SysInfo = 99;
        /// <summary><c>__NR_getuid</c></summary>
        public const int GetUid = 102;
        /// <summary><c>__NR_getgid</c></summary>
        public const int GetGid = 104;
        /// <summary><c>__NR_geteuid</c></summary>
        public const int GetEuid = 107;
        /// <summary><c>__NR_getegid</c></summary>
        public const int GetEgid = 108;
        /// <summary><c>__NR_getppid</c></summary>
        public const int GetPPid = 110;
        /// <summary><c>__NR_setsid</c></summary>
        public const int SetSid = 112;
        /// <summary><c>__NR_setgroups</c></summary>
        public const int SetGroups = 116;
        /// <summary><c>__NR_setresuid</c></summary>
        public const int SetResUid = 117;
        /// <summary><c>__NR_setresgid</c></summary>
        public const int SetResGid = 119;
        /// <summary><c>__NR_capget</c></summary>
        public const int CapGet = 125;
        /// <summary><c>__NR_capset</c></summary>
        public const int CapSet = 126;
        /// <summary><c>__NR_pivot_root</c></summary>
        public const int PivotRoot = 155;
        /// <summary><c>__NR_prctl</c></summary>
        public const int Prctl = 157;
        /// <summary><c>__NR_mount</c></summary>
        public const int Mount = 165;
        /// <summary><c>__NR_umount2</c></summary>
        public const int Umount2 = 166;
        /// <summary><c>__NR_reboot</c></summary>
        public const int Reboot = 169;
        /// <summary><c>__NR_delete_module</c></summary>
        public const int DeleteModule = 176;
        /// <summary><c>__NR_gettid</c></summary>
        public const int GetTid = 186;
        /// <summary><c>__NR_getdents64</c></summary>
        public const int GetDents64 = 217;
        /// <summary><c>__NR_exit_group</c></summary>
        public const int ExitGroup = 231;
        /// <summary><c>__NR_epoll_ctl</c></summary>
        public const int EpollCtl = 233;
        /// <summary><c>__NR_waitid</c></summary>
        public const int WaitId = 247;
        /// <summary><c>__NR_openat</c></summary>
        public const int OpenAt = 257;
        /// <summary><c>__NR_mkdirat</c></summary>
        public const int MkdirAt = 258;
        /// <summary><c>__NR_fchownat</c></summary>
        public const int FchownAt = 260;
        /// <summary><c>__NR_unlinkat</c></summary>
        public const int UnlinkAt = 263;
        /// <summary><c>__NR_symlinkat</c></summary>
        public const int SymlinkAt = 266;
        /// <summary><c>__NR_readlinkat</c></summary>
        public const int ReadLinkAt = 267;
        /// <summary><c>__NR_fchmodat</c></summary>
        public const int FchmodAt = 268;
        /// <summary><c>__NR_unshare</c></summary>
        public const int Unshare = 272;
        /// <summary><c>__NR_splice</c></summary>
        public const int Splice = 275;
        /// <summary><c>__NR_timerfd_create</c></summary>
        public const int TimerFdCreate = 283;
        /// <summary><c>__NR_timerfd_settime</c></summary>
        public const int TimerFdSetTime = 286;
        /// <summary><c>__NR_timerfd_gettime</c></summary>
        public const int TimerFdGetTime = 287;
        /// <summary><c>__NR_accept4</c></summary>
        public const int Accept4 = 288;
        /// <summary><c>__NR_signalfd4</c></summary>
        public const int SignalFd4 = 289;
        /// <summary><c>__NR_eventfd2</c></summary>
        public const int EventFd2 = 290;
        /// <summary><c>__NR_epoll_create1</c></summary>
        public const int EpollCreate1 = 291;
        /// <summary><c>__NR_dup3</c></summary>
        public const int Dup3 = 292;
        /// <summary><c>__NR_pipe2</c></summary>
        public const int Pipe2 = 293;
        /// <summary><c>__NR_prlimit64</c></summary>
        public const int PRLimit64 = 302;
        /// <summary><c>__NR_syncfs</c></summary>
        public const int SyncFs = 306;
        /// <summary><c>__NR_setns</c></summary>
        public const int SetNs = 308;
        /// <summary><c>__NR_finit_module</c></summary>
        public const int FinitModule = 313;
        /// <summary><c>__NR_renameat2</c></summary>
        public const int RenameAt2 = 316;
        /// <summary><c>__NR_seccomp</c></summary>
        public const int Seccomp = 317;
        /// <summary><c>__NR_getrandom</c></summary>
        public const int GetRandom = 318;
        /// <summary><c>__NR_memfd_create</c></summary>
        public const int MemFdCreate = 319;
        /// <summary><c>__NR_execveat</c></summary>
        public const int ExecveAt = 322;
        /// <summary><c>__NR_copy_file_range</c></summary>
        public const int CopyFileRange = 326;
        /// <summary><c>__NR_statx</c></summary>
        public const int Statx = 332;
        /// <summary><c>__NR_pidfd_send_signal</c></summary>
        public const int PidFdSendSignal = 424;
        /// <summary><c>__NR_io_uring_setup</c></summary>
        public const int IoUringSetup = 425;
        /// <summary><c>__NR_io_uring_enter</c></summary>
        public const int IoUringEnter = 426;
        /// <summary><c>__NR_io_uring_register</c></summary>
        public const int IoUringRegister = 427;
        /// <summary><c>__NR_open_tree</c></summary>
        public const int OpenTree = 428;
        /// <summary><c>__NR_move_mount</c></summary>
        public const int MoveMount = 429;
        /// <summary><c>__NR_fsopen</c></summary>
        public const int FsOpen = 430;
        /// <summary><c>__NR_fsconfig</c></summary>
        public const int FsConfig = 431;
        /// <summary><c>__NR_fsmount</c></summary>
        public const int FsMount = 432;
        /// <summary><c>__NR_pidfd_open</c></summary>
        public const int PidFdOpen = 434;
        /// <summary><c>__NR_clone3</c></summary>
        public const int Clone3 = 435;
        /// <summary><c>__NR_close_range</c></summary>
        public const int CloseRange = 436;
        /// <summary><c>__NR_openat2</c></summary>
        public const int OpenAt2 = 437;
        /// <summary><c>__NR_epoll_pwait2</c></summary>
        public const int EpollPWait2 = 441;
        /// <summary><c>__NR_mount_setattr</c></summary>
        public const int MountSetAttr = 442;
        /// <summary><c>__NR_landlock_create_ruleset</c></summary>
        public const int LandlockCreateRuleset = 444;
        /// <summary><c>__NR_landlock_add_rule</c></summary>
        public const int LandlockAddRule = 445;
        /// <summary><c>__NR_landlock_restrict_self</c></summary>
        public const int LandlockRestrictSelf = 446;
        /// <summary><c>__NR_fchmodat2</c></summary>
        public const int FchmodAt2 = 452;
    }

    /// <summary>
    /// Linux <c>aarch64</c> system call numbers (<c>asm-generic/unistd.h</c>).
    /// </summary>
    public static class Arm64
    {
        /// <summary><c>__NR_eventfd2</c></summary>
        public const int EventFd2 = 19;
        /// <summary><c>__NR_epoll_create1</c></summary>
        public const int EpollCreate1 = 20;
        /// <summary><c>__NR_epoll_ctl</c></summary>
        public const int EpollCtl = 21;
        /// <summary><c>__NR_dup3</c></summary>
        public const int Dup3 = 24;
        /// <summary><c>__NR_fcntl</c></summary>
        public const int Fcntl = 25;
        /// <summary><c>__NR_ioctl</c></summary>
        public const int Ioctl = 29;
        /// <summary><c>__NR_mkdirat</c></summary>
        public const int MkdirAt = 34;
        /// <summary><c>__NR_unlinkat</c></summary>
        public const int UnlinkAt = 35;
        /// <summary><c>__NR_symlinkat</c></summary>
        public const int SymlinkAt = 36;
        /// <summary><c>__NR_umount2</c></summary>
        public const int Umount2 = 39;
        /// <summary><c>__NR_mount</c></summary>
        public const int Mount = 40;
        /// <summary><c>__NR_pivot_root</c></summary>
        public const int PivotRoot = 41;
        /// <summary><c>__NR_ftruncate</c></summary>
        public const int Ftruncate = 46;
        /// <summary><c>__NR_chdir</c></summary>
        public const int Chdir = 49;
        /// <summary><c>__NR_fchdir</c></summary>
        public const int Fchdir = 50;
        /// <summary><c>__NR_fchmod</c></summary>
        public const int Fchmod = 52;
        /// <summary><c>__NR_fchmodat</c></summary>
        public const int FchmodAt = 53;
        /// <summary><c>__NR_fchownat</c></summary>
        public const int FchownAt = 54;
        /// <summary><c>__NR_fchown</c></summary>
        public const int Fchown = 55;
        /// <summary><c>__NR_openat</c></summary>
        public const int OpenAt = 56;
        /// <summary><c>__NR_close</c></summary>
        public const int Close = 57;
        /// <summary><c>__NR_pipe2</c></summary>
        public const int Pipe2 = 59;
        /// <summary><c>__NR_getdents64</c></summary>
        public const int GetDents64 = 61;
        /// <summary><c>__NR_lseek</c></summary>
        public const int LSeek = 62;
        /// <summary><c>__NR_read</c></summary>
        public const int Read = 63;
        /// <summary><c>__NR_write</c></summary>
        public const int Write = 64;
        /// <summary><c>__NR_readv</c></summary>
        public const int ReadV = 65;
        /// <summary><c>__NR_writev</c></summary>
        public const int WriteV = 66;
        /// <summary><c>__NR_pread64</c></summary>
        public const int PRead64 = 67;
        /// <summary><c>__NR_pwrite64</c></summary>
        public const int PWrite64 = 68;
        /// <summary><c>__NR_signalfd4</c></summary>
        public const int SignalFd4 = 74;
        /// <summary><c>__NR_splice</c></summary>
        public const int Splice = 76;
        /// <summary><c>__NR_readlinkat</c></summary>
        public const int ReadLinkAt = 78;
        /// <summary><c>__NR_fstat</c></summary>
        public const int Fstat = 80;
        /// <summary><c>__NR_fsync</c></summary>
        public const int Fsync = 82;
        /// <summary><c>__NR_fdatasync</c></summary>
        public const int Fdatasync = 83;
        /// <summary><c>__NR_timerfd_create</c></summary>
        public const int TimerFdCreate = 85;
        /// <summary><c>__NR_timerfd_settime</c></summary>
        public const int TimerFdSetTime = 86;
        /// <summary><c>__NR_timerfd_gettime</c></summary>
        public const int TimerFdGetTime = 87;
        /// <summary><c>__NR_capget</c></summary>
        public const int CapGet = 90;
        /// <summary><c>__NR_capset</c></summary>
        public const int CapSet = 91;
        /// <summary><c>__NR_exit_group</c></summary>
        public const int ExitGroup = 94;
        /// <summary><c>__NR_waitid</c></summary>
        public const int WaitId = 95;
        /// <summary><c>__NR_unshare</c></summary>
        public const int Unshare = 97;
        /// <summary><c>__NR_delete_module</c></summary>
        public const int DeleteModule = 106;
        /// <summary><c>__NR_kill</c></summary>
        public const int Kill = 129;
        /// <summary><c>__NR_rt_sigaction</c></summary>
        public const int RtSigAction = 134;
        /// <summary><c>__NR_rt_sigprocmask</c></summary>
        public const int RtSigProcMask = 135;
        /// <summary><c>__NR_reboot</c></summary>
        public const int Reboot = 142;
        /// <summary><c>__NR_setresuid</c></summary>
        public const int SetResUid = 147;
        /// <summary><c>__NR_setresgid</c></summary>
        public const int SetResGid = 149;
        /// <summary><c>__NR_setsid</c></summary>
        public const int SetSid = 157;
        /// <summary><c>__NR_setgroups</c></summary>
        public const int SetGroups = 159;
        /// <summary><c>__NR_uname</c></summary>
        public const int Uname = 160;
        /// <summary><c>__NR_prctl</c></summary>
        public const int Prctl = 167;
        /// <summary><c>__NR_getpid</c></summary>
        public const int GetPid = 172;
        /// <summary><c>__NR_getppid</c></summary>
        public const int GetPPid = 173;
        /// <summary><c>__NR_getuid</c></summary>
        public const int GetUid = 174;
        /// <summary><c>__NR_geteuid</c></summary>
        public const int GetEuid = 175;
        /// <summary><c>__NR_getgid</c></summary>
        public const int GetGid = 176;
        /// <summary><c>__NR_getegid</c></summary>
        public const int GetEgid = 177;
        /// <summary><c>__NR_gettid</c></summary>
        public const int GetTid = 178;
        /// <summary><c>__NR_sysinfo</c></summary>
        public const int SysInfo = 179;
        /// <summary><c>__NR_socket</c></summary>
        public const int Socket = 198;
        /// <summary><c>__NR_socketpair</c></summary>
        public const int SocketPair = 199;
        /// <summary><c>__NR_bind</c></summary>
        public const int Bind = 200;
        /// <summary><c>__NR_listen</c></summary>
        public const int Listen = 201;
        /// <summary><c>__NR_connect</c></summary>
        public const int Connect = 203;
        /// <summary><c>__NR_sendto</c></summary>
        public const int SendTo = 206;
        /// <summary><c>__NR_recvfrom</c></summary>
        public const int RecvFrom = 207;
        /// <summary><c>__NR_setsockopt</c></summary>
        public const int SetSockOpt = 208;
        /// <summary><c>__NR_getsockopt</c></summary>
        public const int GetSockOpt = 209;
        /// <summary><c>__NR_shutdown</c></summary>
        public const int Shutdown = 210;
        /// <summary><c>__NR_sendmsg</c></summary>
        public const int SendMsg = 211;
        /// <summary><c>__NR_recvmsg</c></summary>
        public const int RecvMsg = 212;
        /// <summary><c>__NR_munmap</c></summary>
        public const int Munmap = 215;
        /// <summary><c>__NR_mmap</c></summary>
        public const int Mmap = 222;
        /// <summary><c>__NR_mprotect</c></summary>
        public const int Mprotect = 226;
        /// <summary><c>__NR_accept4</c></summary>
        public const int Accept4 = 242;
        /// <summary><c>__NR_prlimit64</c></summary>
        public const int PRLimit64 = 261;
        /// <summary><c>__NR_syncfs</c></summary>
        public const int SyncFs = 267;
        /// <summary><c>__NR_setns</c></summary>
        public const int SetNs = 268;
        /// <summary><c>__NR_finit_module</c></summary>
        public const int FinitModule = 273;
        /// <summary><c>__NR_renameat2</c></summary>
        public const int RenameAt2 = 276;
        /// <summary><c>__NR_seccomp</c></summary>
        public const int Seccomp = 277;
        /// <summary><c>__NR_getrandom</c></summary>
        public const int GetRandom = 278;
        /// <summary><c>__NR_memfd_create</c></summary>
        public const int MemFdCreate = 279;
        /// <summary><c>__NR_execveat</c></summary>
        public const int ExecveAt = 281;
        /// <summary><c>__NR_copy_file_range</c></summary>
        public const int CopyFileRange = 285;
        /// <summary><c>__NR_statx</c></summary>
        public const int Statx = 291;
        /// <summary><c>__NR_pidfd_send_signal</c></summary>
        public const int PidFdSendSignal = 424;
        /// <summary><c>__NR_io_uring_setup</c></summary>
        public const int IoUringSetup = 425;
        /// <summary><c>__NR_io_uring_enter</c></summary>
        public const int IoUringEnter = 426;
        /// <summary><c>__NR_io_uring_register</c></summary>
        public const int IoUringRegister = 427;
        /// <summary><c>__NR_open_tree</c></summary>
        public const int OpenTree = 428;
        /// <summary><c>__NR_move_mount</c></summary>
        public const int MoveMount = 429;
        /// <summary><c>__NR_fsopen</c></summary>
        public const int FsOpen = 430;
        /// <summary><c>__NR_fsconfig</c></summary>
        public const int FsConfig = 431;
        /// <summary><c>__NR_fsmount</c></summary>
        public const int FsMount = 432;
        /// <summary><c>__NR_pidfd_open</c></summary>
        public const int PidFdOpen = 434;
        /// <summary><c>__NR_clone3</c></summary>
        public const int Clone3 = 435;
        /// <summary><c>__NR_close_range</c></summary>
        public const int CloseRange = 436;
        /// <summary><c>__NR_openat2</c></summary>
        public const int OpenAt2 = 437;
        /// <summary><c>__NR_epoll_pwait2</c></summary>
        public const int EpollPWait2 = 441;
        /// <summary><c>__NR_mount_setattr</c></summary>
        public const int MountSetAttr = 442;
        /// <summary><c>__NR_landlock_create_ruleset</c></summary>
        public const int LandlockCreateRuleset = 444;
        /// <summary><c>__NR_landlock_add_rule</c></summary>
        public const int LandlockAddRule = 445;
        /// <summary><c>__NR_landlock_restrict_self</c></summary>
        public const int LandlockRestrictSelf = 446;
        /// <summary><c>__NR_fchmodat2</c></summary>
        public const int FchmodAt2 = 452;
    }

    /// <summary>
    /// Gets the Linux system call number for <paramref name="syscall"/> on the current process architecture.
    /// </summary>
    /// <param name="syscall">The architecture-independent syscall identifier.</param>
    /// <returns>The numeric syscall number for the current architecture.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown if the current CPU architecture is not x64 or arm64.</exception>
    public static int GetNumber(LinuxSyscallId syscall) =>
        GetNumber(syscall, LinuxRuntimeInfo.CurrentArchitecture);

    /// <summary>
    /// Gets the Linux system call number for <paramref name="syscall"/> on the specified <paramref name="architecture"/>.
    /// </summary>
    /// <param name="syscall">The architecture-independent syscall identifier.</param>
    /// <param name="architecture">The target Linux CPU architecture.</param>
    /// <returns>The numeric syscall number for <paramref name="architecture"/>.</returns>
    /// <exception cref="PlatformNotSupportedException">Thrown if <paramref name="architecture"/> is not supported.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown if <paramref name="syscall"/> is unknown.</exception>
    public static int GetNumber(LinuxSyscallId syscall, LinuxArchitecture architecture) => architecture switch
    {
        LinuxArchitecture.X64 => GetX64(syscall),
        LinuxArchitecture.Arm64 => GetArm64(syscall),
        _ => throw new PlatformNotSupportedException($"Unsupported Linux architecture: {architecture}."),
    };

    private static int GetX64(LinuxSyscallId syscall) => syscall switch
    {
        LinuxSyscallId.Read => X64.Read,
        LinuxSyscallId.Write => X64.Write,
        LinuxSyscallId.Close => X64.Close,
        LinuxSyscallId.Fstat => X64.Fstat,
        LinuxSyscallId.LSeek => X64.LSeek,
        LinuxSyscallId.Mmap => X64.Mmap,
        LinuxSyscallId.Mprotect => X64.Mprotect,
        LinuxSyscallId.Munmap => X64.Munmap,
        LinuxSyscallId.RtSigAction => X64.RtSigAction,
        LinuxSyscallId.RtSigProcMask => X64.RtSigProcMask,
        LinuxSyscallId.Ioctl => X64.Ioctl,
        LinuxSyscallId.PRead64 => X64.PRead64,
        LinuxSyscallId.PWrite64 => X64.PWrite64,
        LinuxSyscallId.ReadV => X64.ReadV,
        LinuxSyscallId.WriteV => X64.WriteV,
        LinuxSyscallId.Pipe2 => X64.Pipe2,
        LinuxSyscallId.Dup3 => X64.Dup3,
        LinuxSyscallId.GetPid => X64.GetPid,
        LinuxSyscallId.GetPPid => X64.GetPPid,
        LinuxSyscallId.GetTid => X64.GetTid,
        LinuxSyscallId.GetUid => X64.GetUid,
        LinuxSyscallId.GetEuid => X64.GetEuid,
        LinuxSyscallId.GetGid => X64.GetGid,
        LinuxSyscallId.GetEgid => X64.GetEgid,
        LinuxSyscallId.SetResUid => X64.SetResUid,
        LinuxSyscallId.SetResGid => X64.SetResGid,
        LinuxSyscallId.SetGroups => X64.SetGroups,
        LinuxSyscallId.SetSid => X64.SetSid,
        LinuxSyscallId.Socket => X64.Socket,
        LinuxSyscallId.Connect => X64.Connect,
        LinuxSyscallId.Accept4 => X64.Accept4,
        LinuxSyscallId.SendTo => X64.SendTo,
        LinuxSyscallId.RecvFrom => X64.RecvFrom,
        LinuxSyscallId.SendMsg => X64.SendMsg,
        LinuxSyscallId.RecvMsg => X64.RecvMsg,
        LinuxSyscallId.Shutdown => X64.Shutdown,
        LinuxSyscallId.Bind => X64.Bind,
        LinuxSyscallId.Listen => X64.Listen,
        LinuxSyscallId.SocketPair => X64.SocketPair,
        LinuxSyscallId.SetSockOpt => X64.SetSockOpt,
        LinuxSyscallId.GetSockOpt => X64.GetSockOpt,
        LinuxSyscallId.Clone3 => X64.Clone3,
        LinuxSyscallId.ExecveAt => X64.ExecveAt,
        LinuxSyscallId.ExitGroup => X64.ExitGroup,
        LinuxSyscallId.WaitId => X64.WaitId,
        LinuxSyscallId.Kill => X64.Kill,
        LinuxSyscallId.Uname => X64.Uname,
        LinuxSyscallId.Fcntl => X64.Fcntl,
        LinuxSyscallId.Fsync => X64.Fsync,
        LinuxSyscallId.Fdatasync => X64.Fdatasync,
        LinuxSyscallId.SyncFs => X64.SyncFs,
        LinuxSyscallId.Ftruncate => X64.Ftruncate,
        LinuxSyscallId.GetDents64 => X64.GetDents64,
        LinuxSyscallId.Chdir => X64.Chdir,
        LinuxSyscallId.Fchdir => X64.Fchdir,
        LinuxSyscallId.OpenAt => X64.OpenAt,
        LinuxSyscallId.RenameAt2 => X64.RenameAt2,
        LinuxSyscallId.MkdirAt => X64.MkdirAt,
        LinuxSyscallId.UnlinkAt => X64.UnlinkAt,
        LinuxSyscallId.SymlinkAt => X64.SymlinkAt,
        LinuxSyscallId.ReadLinkAt => X64.ReadLinkAt,
        LinuxSyscallId.Mount => X64.Mount,
        LinuxSyscallId.Umount2 => X64.Umount2,
        LinuxSyscallId.PivotRoot => X64.PivotRoot,
        LinuxSyscallId.Prctl => X64.Prctl,
        LinuxSyscallId.PRLimit64 => X64.PRLimit64,
        LinuxSyscallId.CapGet => X64.CapGet,
        LinuxSyscallId.CapSet => X64.CapSet,
        LinuxSyscallId.SysInfo => X64.SysInfo,
        LinuxSyscallId.Reboot => X64.Reboot,
        LinuxSyscallId.Unshare => X64.Unshare,
        LinuxSyscallId.SetNs => X64.SetNs,
        LinuxSyscallId.Splice => X64.Splice,
        LinuxSyscallId.CopyFileRange => X64.CopyFileRange,
        LinuxSyscallId.EpollCreate1 => X64.EpollCreate1,
        LinuxSyscallId.EpollCtl => X64.EpollCtl,
        LinuxSyscallId.EpollPWait2 => X64.EpollPWait2,
        LinuxSyscallId.EventFd2 => X64.EventFd2,
        LinuxSyscallId.TimerFdCreate => X64.TimerFdCreate,
        LinuxSyscallId.TimerFdSetTime => X64.TimerFdSetTime,
        LinuxSyscallId.TimerFdGetTime => X64.TimerFdGetTime,
        LinuxSyscallId.SignalFd4 => X64.SignalFd4,
        LinuxSyscallId.MemFdCreate => X64.MemFdCreate,
        LinuxSyscallId.GetRandom => X64.GetRandom,
        LinuxSyscallId.Seccomp => X64.Seccomp,
        LinuxSyscallId.Statx => X64.Statx,
        LinuxSyscallId.PidFdSendSignal => X64.PidFdSendSignal,
        LinuxSyscallId.IoUringSetup => X64.IoUringSetup,
        LinuxSyscallId.IoUringEnter => X64.IoUringEnter,
        LinuxSyscallId.IoUringRegister => X64.IoUringRegister,
        LinuxSyscallId.OpenTree => X64.OpenTree,
        LinuxSyscallId.MoveMount => X64.MoveMount,
        LinuxSyscallId.FsOpen => X64.FsOpen,
        LinuxSyscallId.FsConfig => X64.FsConfig,
        LinuxSyscallId.FsMount => X64.FsMount,
        LinuxSyscallId.PidFdOpen => X64.PidFdOpen,
        LinuxSyscallId.CloseRange => X64.CloseRange,
        LinuxSyscallId.OpenAt2 => X64.OpenAt2,
        LinuxSyscallId.MountSetAttr => X64.MountSetAttr,
        LinuxSyscallId.LandlockCreateRuleset => X64.LandlockCreateRuleset,
        LinuxSyscallId.LandlockAddRule => X64.LandlockAddRule,
        LinuxSyscallId.LandlockRestrictSelf => X64.LandlockRestrictSelf,
        LinuxSyscallId.FinitModule => X64.FinitModule,
        LinuxSyscallId.DeleteModule => X64.DeleteModule,
        LinuxSyscallId.Fchmod => X64.Fchmod,
        LinuxSyscallId.Fchown => X64.Fchown,
        LinuxSyscallId.FchmodAt => X64.FchmodAt,
        LinuxSyscallId.FchmodAt2 => X64.FchmodAt2,
        LinuxSyscallId.FchownAt => X64.FchownAt,
        _ => throw new ArgumentOutOfRangeException(nameof(syscall), syscall, "Unknown Linux syscall identifier."),
    };

    private static int GetArm64(LinuxSyscallId syscall) => syscall switch
    {
        LinuxSyscallId.Read => Arm64.Read,
        LinuxSyscallId.Write => Arm64.Write,
        LinuxSyscallId.Close => Arm64.Close,
        LinuxSyscallId.Fstat => Arm64.Fstat,
        LinuxSyscallId.LSeek => Arm64.LSeek,
        LinuxSyscallId.Mmap => Arm64.Mmap,
        LinuxSyscallId.Mprotect => Arm64.Mprotect,
        LinuxSyscallId.Munmap => Arm64.Munmap,
        LinuxSyscallId.RtSigAction => Arm64.RtSigAction,
        LinuxSyscallId.RtSigProcMask => Arm64.RtSigProcMask,
        LinuxSyscallId.Ioctl => Arm64.Ioctl,
        LinuxSyscallId.PRead64 => Arm64.PRead64,
        LinuxSyscallId.PWrite64 => Arm64.PWrite64,
        LinuxSyscallId.ReadV => Arm64.ReadV,
        LinuxSyscallId.WriteV => Arm64.WriteV,
        LinuxSyscallId.Pipe2 => Arm64.Pipe2,
        LinuxSyscallId.Dup3 => Arm64.Dup3,
        LinuxSyscallId.GetPid => Arm64.GetPid,
        LinuxSyscallId.GetPPid => Arm64.GetPPid,
        LinuxSyscallId.GetTid => Arm64.GetTid,
        LinuxSyscallId.GetUid => Arm64.GetUid,
        LinuxSyscallId.GetEuid => Arm64.GetEuid,
        LinuxSyscallId.GetGid => Arm64.GetGid,
        LinuxSyscallId.GetEgid => Arm64.GetEgid,
        LinuxSyscallId.SetResUid => Arm64.SetResUid,
        LinuxSyscallId.SetResGid => Arm64.SetResGid,
        LinuxSyscallId.SetGroups => Arm64.SetGroups,
        LinuxSyscallId.SetSid => Arm64.SetSid,
        LinuxSyscallId.Socket => Arm64.Socket,
        LinuxSyscallId.Connect => Arm64.Connect,
        LinuxSyscallId.Accept4 => Arm64.Accept4,
        LinuxSyscallId.SendTo => Arm64.SendTo,
        LinuxSyscallId.RecvFrom => Arm64.RecvFrom,
        LinuxSyscallId.SendMsg => Arm64.SendMsg,
        LinuxSyscallId.RecvMsg => Arm64.RecvMsg,
        LinuxSyscallId.Shutdown => Arm64.Shutdown,
        LinuxSyscallId.Bind => Arm64.Bind,
        LinuxSyscallId.Listen => Arm64.Listen,
        LinuxSyscallId.SocketPair => Arm64.SocketPair,
        LinuxSyscallId.SetSockOpt => Arm64.SetSockOpt,
        LinuxSyscallId.GetSockOpt => Arm64.GetSockOpt,
        LinuxSyscallId.Clone3 => Arm64.Clone3,
        LinuxSyscallId.ExecveAt => Arm64.ExecveAt,
        LinuxSyscallId.ExitGroup => Arm64.ExitGroup,
        LinuxSyscallId.WaitId => Arm64.WaitId,
        LinuxSyscallId.Kill => Arm64.Kill,
        LinuxSyscallId.Uname => Arm64.Uname,
        LinuxSyscallId.Fcntl => Arm64.Fcntl,
        LinuxSyscallId.Fsync => Arm64.Fsync,
        LinuxSyscallId.Fdatasync => Arm64.Fdatasync,
        LinuxSyscallId.SyncFs => Arm64.SyncFs,
        LinuxSyscallId.Ftruncate => Arm64.Ftruncate,
        LinuxSyscallId.GetDents64 => Arm64.GetDents64,
        LinuxSyscallId.Chdir => Arm64.Chdir,
        LinuxSyscallId.Fchdir => Arm64.Fchdir,
        LinuxSyscallId.OpenAt => Arm64.OpenAt,
        LinuxSyscallId.RenameAt2 => Arm64.RenameAt2,
        LinuxSyscallId.MkdirAt => Arm64.MkdirAt,
        LinuxSyscallId.UnlinkAt => Arm64.UnlinkAt,
        LinuxSyscallId.SymlinkAt => Arm64.SymlinkAt,
        LinuxSyscallId.ReadLinkAt => Arm64.ReadLinkAt,
        LinuxSyscallId.Mount => Arm64.Mount,
        LinuxSyscallId.Umount2 => Arm64.Umount2,
        LinuxSyscallId.PivotRoot => Arm64.PivotRoot,
        LinuxSyscallId.Prctl => Arm64.Prctl,
        LinuxSyscallId.PRLimit64 => Arm64.PRLimit64,
        LinuxSyscallId.CapGet => Arm64.CapGet,
        LinuxSyscallId.CapSet => Arm64.CapSet,
        LinuxSyscallId.SysInfo => Arm64.SysInfo,
        LinuxSyscallId.Reboot => Arm64.Reboot,
        LinuxSyscallId.Unshare => Arm64.Unshare,
        LinuxSyscallId.SetNs => Arm64.SetNs,
        LinuxSyscallId.Splice => Arm64.Splice,
        LinuxSyscallId.CopyFileRange => Arm64.CopyFileRange,
        LinuxSyscallId.EpollCreate1 => Arm64.EpollCreate1,
        LinuxSyscallId.EpollCtl => Arm64.EpollCtl,
        LinuxSyscallId.EpollPWait2 => Arm64.EpollPWait2,
        LinuxSyscallId.EventFd2 => Arm64.EventFd2,
        LinuxSyscallId.TimerFdCreate => Arm64.TimerFdCreate,
        LinuxSyscallId.TimerFdSetTime => Arm64.TimerFdSetTime,
        LinuxSyscallId.TimerFdGetTime => Arm64.TimerFdGetTime,
        LinuxSyscallId.SignalFd4 => Arm64.SignalFd4,
        LinuxSyscallId.MemFdCreate => Arm64.MemFdCreate,
        LinuxSyscallId.GetRandom => Arm64.GetRandom,
        LinuxSyscallId.Seccomp => Arm64.Seccomp,
        LinuxSyscallId.Statx => Arm64.Statx,
        LinuxSyscallId.PidFdSendSignal => Arm64.PidFdSendSignal,
        LinuxSyscallId.IoUringSetup => Arm64.IoUringSetup,
        LinuxSyscallId.IoUringEnter => Arm64.IoUringEnter,
        LinuxSyscallId.IoUringRegister => Arm64.IoUringRegister,
        LinuxSyscallId.OpenTree => Arm64.OpenTree,
        LinuxSyscallId.MoveMount => Arm64.MoveMount,
        LinuxSyscallId.FsOpen => Arm64.FsOpen,
        LinuxSyscallId.FsConfig => Arm64.FsConfig,
        LinuxSyscallId.FsMount => Arm64.FsMount,
        LinuxSyscallId.PidFdOpen => Arm64.PidFdOpen,
        LinuxSyscallId.CloseRange => Arm64.CloseRange,
        LinuxSyscallId.OpenAt2 => Arm64.OpenAt2,
        LinuxSyscallId.MountSetAttr => Arm64.MountSetAttr,
        LinuxSyscallId.LandlockCreateRuleset => Arm64.LandlockCreateRuleset,
        LinuxSyscallId.LandlockAddRule => Arm64.LandlockAddRule,
        LinuxSyscallId.LandlockRestrictSelf => Arm64.LandlockRestrictSelf,
        LinuxSyscallId.FinitModule => Arm64.FinitModule,
        LinuxSyscallId.DeleteModule => Arm64.DeleteModule,
        LinuxSyscallId.Fchmod => Arm64.Fchmod,
        LinuxSyscallId.Fchown => Arm64.Fchown,
        LinuxSyscallId.FchmodAt => Arm64.FchmodAt,
        LinuxSyscallId.FchmodAt2 => Arm64.FchmodAt2,
        LinuxSyscallId.FchownAt => Arm64.FchownAt,
        _ => throw new ArgumentOutOfRangeException(nameof(syscall), syscall, "Unknown Linux syscall identifier."),
    };
}
