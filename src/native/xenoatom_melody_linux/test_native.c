/* Local functional tests. The shim remains freestanding; only this test host uses libc. */
#define _GNU_SOURCE
#include "xenoatom_melody_linux.c"
#include <assert.h>
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <linux/sched.h>
#include <linux/seccomp.h>
#include <sys/mount.h>
#include <sys/prctl.h>
#include <sys/syscall.h>
#include <sys/stat.h>
#include <sys/wait.h>
#include <unistd.h>

#define CHECK_SYSCALL(name) _Static_assert(XL_SYS_##name == SYS_##name, "syscall " #name)
CHECK_SYSCALL(read); CHECK_SYSCALL(write); CHECK_SYSCALL(close); CHECK_SYSCALL(fcntl);
CHECK_SYSCALL(dup3); CHECK_SYSCALL(pipe2); CHECK_SYSCALL(socketpair); CHECK_SYSCALL(sendto);
CHECK_SYSCALL(rt_sigaction); CHECK_SYSCALL(rt_sigprocmask); CHECK_SYSCALL(prctl);
CHECK_SYSCALL(getpid); CHECK_SYSCALL(getppid); CHECK_SYSCALL(getgroups); CHECK_SYSCALL(setgroups);
CHECK_SYSCALL(setresuid); CHECK_SYSCALL(setresgid); CHECK_SYSCALL(setsid);
CHECK_SYSCALL(chdir); CHECK_SYSCALL(openat); CHECK_SYSCALL(setns);
CHECK_SYSCALL(capget); CHECK_SYSCALL(capset);
CHECK_SYSCALL(prlimit64); CHECK_SYSCALL(seccomp); CHECK_SYSCALL(execveat); CHECK_SYSCALL(clone3);
CHECK_SYSCALL(pidfd_send_signal); CHECK_SYSCALL(waitid); CHECK_SYSCALL(close_range);
CHECK_SYSCALL(landlock_restrict_self); CHECK_SYSCALL(ppoll); CHECK_SYSCALL(exit_group);
_Static_assert(XL_O_CLOEXEC == O_CLOEXEC && XL_O_PATH == O_PATH, "open flags");
_Static_assert(XL_CLONE_NEWUSER == CLONE_NEWUSER && XL_CLONE_NEWNS == CLONE_NEWNS, "namespace flags");
_Static_assert(XL_CLONE_PIDFD == CLONE_PIDFD && XL_CLONE_CLEAR_SIGHAND == CLONE_CLEAR_SIGHAND, "clone flags");
_Static_assert(XL_PR_SET_PDEATHSIG == PR_SET_PDEATHSIG && XL_PR_CAPBSET_DROP == PR_CAPBSET_DROP, "prctl flags");
_Static_assert(XL_PR_SET_KEEPCAPS == PR_SET_KEEPCAPS && XL_PR_CAP_AMBIENT_RAISE == PR_CAP_AMBIENT_RAISE, "ambient capabilities");
_Static_assert(XL_PR_SET_NO_NEW_PRIVS == PR_SET_NO_NEW_PRIVS, "no_new_privs");
_Static_assert(XL_SECCOMP_SET_MODE_FILTER == SECCOMP_SET_MODE_FILTER, "seccomp operation");

/* Values of the v7.3 UAPI headers, which the headers of the build host can predate. */
#ifdef CLONE_AUTOREAP
_Static_assert(XL_CLONE_AUTOREAP == CLONE_AUTOREAP && XL_CLONE_NNP == CLONE_NNP, "clone flags of Linux 7.1");
_Static_assert(XL_CLONE_PIDFD_AUTOKILL == CLONE_PIDFD_AUTOKILL, "autokill flag");
#endif
_Static_assert(sizeof(struct xl_pollfd) == sizeof(struct pollfd), "pollfd size");
_Static_assert(offsetof(struct xl_pollfd, revents) == offsetof(struct pollfd, revents), "pollfd revents");
#ifndef OPEN_TREE_NAMESPACE
#define OPEN_TREE_NAMESPACE (1 << 1)
#endif
_Static_assert(OPEN_TREE_NAMESPACE == 2, "open_tree flag of Linux 7.0");
#define AUTOKILL_FLAGS (XL_CLONE_AUTOREAP | XL_CLONE_NNP | XL_CLONE_PIDFD_AUTOKILL)

static xenolinux_spawn_spec base_spec(void) {
    static const char* const args[] = { "/bin/true", NULL };
    static const char* const env[] = { NULL };
    xenolinux_spawn_spec s = {0};
    s.struct_size = sizeof(s);
    s.abi_version = XENOLINUX_ABI_VERSION;
    s.flags = XENOLINUX_SPAWN_FLAG_CLOSE_OTHER_FDS |
        XENOLINUX_SPAWN_FLAG_SET_NO_NEW_PRIVS | XENOLINUX_SPAWN_FLAG_RESET_SIGNALS;
    s.exit_signal = SIGCHLD;
    s.cgroup_fd = s.mount_namespace_fd = s.landlock_ruleset_fd = -1;
    s.exec_dir_or_file_fd = AT_FDCWD;
    s.exec_path = "/bin/true";
    s.argv = args;
    s.envp = env;
    return s;
}

static xenolinux_spawn_spec sleeper_spec(void) {
    static const char* const args[] = { "/proc/self/exe", "child-sleep", NULL };
    xenolinux_spawn_spec s = base_spec();
    s.exec_path = "/proc/self/exe";
    s.argv = args;
    s.clone_flags = AUTOKILL_FLAGS;
    s.exit_signal = 0;
    return s;
}

/* True when the process of the pidfd was reaped within the timeout. */
static int gone(int pidfd, int timeout_ms) {
    struct pollfd p = { pidfd, 0, 0 };
    return poll(&p, 1, timeout_ms) == 1 && (p.revents & POLLHUP) != 0;
}

static volatile sig_atomic_t notified;

static void record_sigchld(int sig) {
    (void)sig;
    notified = 1;
}

/* The lifetime follows the supervisor whether it exits normally or dies without cleanup. */
static void test_supervisor_exit(int crash) {
    int status;
    int channel[2];
    assert(pipe2(channel, O_CLOEXEC) == 0);
    pid_t supervisor = fork();
    assert(supervisor >= 0);
    if (supervisor == 0) {
        xenolinux_spawn_spec s = sleeper_spec();
        xenolinux_spawn_result result;
        if (xenolinux_spawn(&s, &result) != 0) _exit(1);
        if (write(channel[1], &result.pid, sizeof(result.pid)) != sizeof(result.pid)) _exit(1);
        raise(SIGSTOP);
        _exit(0);
    }
    close(channel[1]);
    int pid = -1;
    assert(read(channel[0], &pid, sizeof(pid)) == sizeof(pid));
    assert(waitpid(supervisor, &status, WUNTRACED) == supervisor && WIFSTOPPED(status));
    int observer = (int)syscall(SYS_pidfd_open, pid, 0);
    assert(observer >= 0 && !gone(observer, 200));
    assert(kill(supervisor, crash ? SIGKILL : SIGCONT) == 0);
    assert(waitpid(supervisor, &status, 0) == supervisor);
    assert(crash ? WIFSIGNALED(status) : WIFEXITED(status) && WEXITSTATUS(status) == 0);
    assert(gone(observer, 10000));
    close(observer);
    close(channel[0]);
}

static void test_autokill(void) {
    test_supervisor_exit(0);
    test_supervisor_exit(1);

    int status;
    /* A runtime SIGCHLD handler must not see the supervisor's auto-reaped children. */
    struct sigaction action = {0}, previous;
    action.sa_handler = record_sigchld;
    assert(sigaction(SIGCHLD, &action, &previous) == 0);

    /* The launcher returns after the end of a child that failed its setup, and leaves no zombie. */
    xenolinux_spawn_spec s = sleeper_spec();
    xenolinux_spawn_result result;
    s.exec_path = "/definitely/missing/xenoatom-test";
    assert(xenolinux_spawn(&s, &result) == -ENOENT && result.failed_stage == XENOLINUX_STAGE_EXEC);
    assert(waitpid(-1, &status, __WALL | WNOHANG) == -1 && errno == ECHILD);

    /* Closing the pidfd ends the child, and no wait returns it. */
    s = sleeper_spec();
    assert(xenolinux_spawn(&s, &result) == 0);
    int observer = (int)syscall(SYS_pidfd_open, result.pid, 0);
    assert(observer >= 0);
    close(result.pidfd);
    assert(gone(observer, 10000));
    assert(waitpid(-1, &status, __WALL) == -1 && errno == ECHILD);
    assert(!notified);
    assert(sigaction(SIGCHLD, &previous, NULL) == 0);
    close(observer);
}

int main(int argc, char** argv) {
    if (argc > 1 && strcmp(argv[1], "child-sleep") == 0) {
        for (;;) pause();
    }
    if (argc > 1 && strcmp(argv[1], "child-namespace") == 0) {
        /* This helper is exec'd in its own user + mount namespaces: its mounts do not reach the host. */
        char root[] = "/tmp/xenolinux-view-XXXXXX";
        char work[64];
        assert(mkdtemp(root) != NULL);
        if (mount("tmpfs", root, "tmpfs", MS_NOSUID | MS_NODEV, "size=1m") != 0) {
            assert(rmdir(root) == 0);
            return 77; /* Host policy may forbid user-namespace mounts. */
        }
        snprintf(work, sizeof(work), "%s/work", root);
        assert(mkdir(work, 0755) == 0);
        int view = (int)syscall(SYS_open_tree, AT_FDCWD, root, OPEN_TREE_NAMESPACE | O_CLOEXEC);
        int view_error = errno;
        assert(umount2(root, MNT_DETACH) == 0 && rmdir(root) == 0);
        if (view < 0) {
            assert(view_error == EINVAL);
            return 78;
        }

        /* The program and the working directory are looked up in the namespace, where only /work exists. */
        xenolinux_spawn_result result;
        xenolinux_spawn_spec nested = base_spec();
        nested.mount_namespace_fd = view;
        nested.working_directory = "/work";
        assert(xenolinux_spawn(&nested, &result) == -ENOENT && result.failed_stage == XENOLINUX_STAGE_EXEC);
        nested.working_directory = "/tmp";
        assert(xenolinux_spawn(&nested, &result) == -ENOENT && result.failed_stage == XENOLINUX_STAGE_CHDIR);
        nested.mount_namespace_fd = open("/dev/null", O_RDONLY | O_CLOEXEC);
        assert(xenolinux_spawn(&nested, &result) == -EINVAL && result.failed_stage == XENOLINUX_STAGE_MOUNT);
        return 0;
    }
    if (argc > 1 && strcmp(argv[1], "child-signals") == 0) {
        sigset_t mask;
        struct sigaction action;
        assert(sigprocmask(SIG_SETMASK, NULL, &mask) == 0);
        assert(!sigismember(&mask, SIGUSR1));
        assert(sigaction(SIGPIPE, NULL, &action) == 0);
        assert(action.sa_handler == SIG_DFL);
        return 0;
    }
    _Static_assert(sizeof(struct xl_kernel_sigaction) == 32, "kernel sigaction size");
    _Static_assert(offsetof(struct xl_kernel_sigaction, sa_mask) == 24, "kernel sigaction mask");
    xenolinux_spawn_spec s = base_spec();
    assert(xl_validate_spec(&s) == 0);
    s.clone_flags = 0x400; /* Only inspect validation; never clone with shared tables. */
    assert(xl_validate_spec(&s) == EINVAL);
    s = base_spec();
    s.exit_signal = 0;
    assert(xl_validate_spec(&s) == EINVAL);
    s = sleeper_spec();
    assert(xl_validate_spec(&s) == 0);
    s.exit_signal = SIGCHLD; /* Only valid without CLONE_AUTOREAP. */
    assert(xl_validate_spec(&s) == EINVAL);
    s = base_spec();
    s.clone_flags = XL_CLONE_PIDFD_AUTOKILL | XL_CLONE_NNP; /* Needs CLONE_AUTOREAP. */
    assert(xl_validate_spec(&s) == EINVAL);
    s = base_spec();
    s.mount_namespace_fd = 1 << 20;
    assert(xl_validate_spec(&s) == EBADF);
    s = base_spec();
    s.flags |= XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY;
    assert(xl_validate_spec(&s) == EINVAL);
    static const uint32_t groups[] = { 27, 98 };
    s = base_spec();
    s.groups = groups;
    s.group_count = 2;
    assert(xl_validate_spec(&s) == EINVAL); /* Needs the flag that replaces the groups. */
    s.flags |= XENOLINUX_SPAWN_FLAG_DROP_SUPPLEMENTARY_GROUPS;
    assert(xl_validate_spec(&s) == 0);
    s.group_count = XENOLINUX_MAX_GROUPS + 1;
    assert(xl_validate_spec(&s) == EINVAL);

    s = base_spec();
    xenolinux_spawn_result result;
    int rc = xenolinux_spawn(&s, &result);
    if (rc == -ENOSYS || rc == -EPERM) {
        puts("SKIP: clone3 unavailable under host policy; validation tests passed.");
        return 0;
    }
    assert(rc == 0);
    int status;
    assert(waitpid(result.pid, &status, 0) == result.pid);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    close(result.pidfd);

    s.exec_path = "/definitely/missing/xenoatom-test";
    assert(xenolinux_spawn(&s, &result) == -ENOENT);
    assert(result.failed_stage == XENOLINUX_STAGE_EXEC && result.pidfd == -1);
    assert(waitpid(-1, &status, WNOHANG) == -1 && errno == ECHILD);

    sigset_t mask, old_mask;
    sigemptyset(&mask);
    sigaddset(&mask, SIGUSR1);
    assert(sigprocmask(SIG_BLOCK, &mask, &old_mask) == 0);
    void (*old_handler)(int) = signal(SIGPIPE, SIG_IGN);
    const char* const child_args[] = { "/proc/self/exe", "child-signals", NULL };
    s = base_spec();
    s.exec_path = "/proc/self/exe";
    s.argv = child_args;
    assert(xenolinux_spawn(&s, &result) == 0);
    assert(waitpid(result.pid, &status, 0) == result.pid);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    close(result.pidfd);
    assert(sigprocmask(SIG_SETMASK, NULL, &mask) == 0 && sigismember(&mask, SIGUSR1));
    assert(sigprocmask(SIG_SETMASK, &old_mask, NULL) == 0);
    signal(SIGPIPE, old_handler);

    /* A leased executable must survive remapping of its original slot, including self-maps. */
    int executable = open("/bin/true", O_PATH | O_CLOEXEC);
    int data = open("/dev/null", O_RDONLY | O_CLOEXEC);
    assert(executable >= 0 && data >= 0);
    s = base_spec();
    s.exec_dir_or_file_fd = executable;
    s.exec_path = "";
    s.flags |= XENOLINUX_SPAWN_FLAG_EXEC_EMPTY_PATH;
    xenolinux_fd_map maps[] = { {data, executable, 0, 0}, {executable, data, 0, 0} };
    s.fd_maps = maps;
    s.fd_map_count = 2;
    assert(xenolinux_spawn(&s, &result) == 0);
    assert(waitpid(result.pid, &status, 0) == result.pid);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    close(result.pidfd);
    maps[0].source_fd = executable;
    maps[1].source_fd = data;
    assert(xenolinux_spawn(&s, &result) == 0);
    assert(waitpid(result.pid, &status, 0) == result.pid);
    assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
    close(result.pidfd);
    close(executable);
    close(data);

    s = base_spec();
    s.flags |= XENOLINUX_SPAWN_FLAG_DROP_CAPS;
    rc = xenolinux_spawn(&s, &result);
    if (rc == 0) {
        assert(waitpid(result.pid, &status, 0) == result.pid);
        assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
        close(result.pidfd);
    } else {
        assert(rc == -EPERM && result.failed_stage == XENOLINUX_STAGE_CAPABILITIES);
        assert(waitpid(-1, &status, WNOHANG) == -1 && errno == ECHILD);
    }

    char uid_map[64], gid_map[64];
    snprintf(uid_map, sizeof(uid_map), "0 %u 1\n", (unsigned)getuid());
    snprintf(gid_map, sizeof(gid_map), "0 %u 1\n", (unsigned)getgid());
    s = base_spec();
    s.clone_flags = CLONE_NEWUSER;
    s.flags |= XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY |
        XENOLINUX_SPAWN_FLAG_DROP_SUPPLEMENTARY_GROUPS | XENOLINUX_SPAWN_FLAG_SET_UID_GID;
    s.uid_map = uid_map; s.uid_map_len = strlen(uid_map);
    s.gid_map = gid_map; s.gid_map_len = strlen(gid_map);
    rc = xenolinux_spawn(&s, &result);
    if (rc == -EPERM && (result.failed_stage == XENOLINUX_STAGE_CLONE3 || result.failed_stage == XENOLINUX_STAGE_USERNS_MAP)) {
        puts("SKIP: user namespaces denied by host policy.");
    } else if (getgroups(0, NULL) > 0) {
        assert(rc == -EPERM && result.failed_stage == XENOLINUX_STAGE_CREDENTIALS);
        assert(waitpid(-1, &status, WNOHANG) == -1 && errno == ECHILD);
    } else {
        assert(rc == 0);
        assert(waitpid(result.pid, &status, 0) == result.pid);
        assert(WIFEXITED(status) && WEXITSTATUS(status) == 0);
        close(result.pidfd);
    }

    const char* const namespace_args[] = { "/proc/self/exe", "child-namespace", NULL };
    s = base_spec();
    s.clone_flags = CLONE_NEWUSER | CLONE_NEWNS;
    s.flags |= XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY | XENOLINUX_SPAWN_FLAG_SET_UID_GID;
    s.uid_map = uid_map; s.uid_map_len = strlen(uid_map);
    s.gid_map = gid_map; s.gid_map_len = strlen(gid_map);
    s.exec_path = "/proc/self/exe"; s.argv = namespace_args;
    rc = xenolinux_spawn(&s, &result);
    if (rc == -EPERM || rc == -EACCES) {
        puts("SKIP: private user namespaces denied by host policy.");
    } else {
        assert(rc == 0);
        assert(waitpid(result.pid, &status, 0) == result.pid);
        assert(WIFEXITED(status));
        if (WEXITSTATUS(status) == 77) puts("SKIP: tmpfs mounts denied in user namespace.");
        else if (WEXITSTATUS(status) == 78) puts("SKIP: OPEN_TREE_NAMESPACE requires Linux 7.0.");
        else assert(WEXITSTATUS(status) == 0);
        close(result.pidfd);
    }
    s = sleeper_spec();
    rc = xenolinux_spawn(&s, &result);
    if (rc == -EINVAL && result.failed_stage == XENOLINUX_STAGE_CLONE3) {
        puts("SKIP: CLONE_PIDFD_AUTOKILL requires Linux 7.1.");
    } else {
        assert(rc == 0);
        close(result.pidfd);
        test_autokill();
        puts("PASS: a child ends with its supervisor (CLONE_PIDFD_AUTOKILL).");
    }
    puts("PASS: native ABI, validation, spawn, exec-failure cleanup and FD remapping.");
    return 0;
}
