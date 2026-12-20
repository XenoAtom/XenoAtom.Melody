/* Local functional tests. The shim remains freestanding; only this test host uses libc. */
#define _GNU_SOURCE
#include "xenoatom_linux.c"
#include <assert.h>
#include <errno.h>
#include <fcntl.h>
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
CHECK_SYSCALL(chdir); CHECK_SYSCALL(fchdir); CHECK_SYSCALL(openat); CHECK_SYSCALL(mount);
CHECK_SYSCALL(umount2); CHECK_SYSCALL(pivot_root); CHECK_SYSCALL(capget); CHECK_SYSCALL(capset);
CHECK_SYSCALL(prlimit64); CHECK_SYSCALL(seccomp); CHECK_SYSCALL(execveat); CHECK_SYSCALL(clone3);
CHECK_SYSCALL(pidfd_send_signal); CHECK_SYSCALL(waitid); CHECK_SYSCALL(close_range);
CHECK_SYSCALL(landlock_restrict_self); CHECK_SYSCALL(exit_group);
_Static_assert(XL_O_CLOEXEC == O_CLOEXEC && XL_O_PATH == O_PATH, "open flags");
_Static_assert(XL_CLONE_NEWUSER == CLONE_NEWUSER && XL_CLONE_NEWNS == CLONE_NEWNS, "namespace flags");
_Static_assert(XL_CLONE_PIDFD == CLONE_PIDFD && XL_CLONE_CLEAR_SIGHAND == CLONE_CLEAR_SIGHAND, "clone flags");
_Static_assert(XL_PR_SET_PDEATHSIG == PR_SET_PDEATHSIG && XL_PR_CAPBSET_DROP == PR_CAPBSET_DROP, "prctl flags");
_Static_assert(XL_PR_SET_NO_NEW_PRIVS == PR_SET_NO_NEW_PRIVS, "no_new_privs");
_Static_assert(XL_MS_PRIVATE == MS_PRIVATE && XL_MS_REC == MS_REC, "mount flags");
_Static_assert(XL_SECCOMP_SET_MODE_FILTER == SECCOMP_SET_MODE_FILTER, "seccomp operation");

static xenolinux_spawn_spec base_spec(void) {
    static const char* const args[] = { "/bin/true", NULL };
    static const char* const env[] = { NULL };
    xenolinux_spawn_spec s = {0};
    s.struct_size = sizeof(s);
    s.abi_version = XENOLINUX_ABI_VERSION;
    s.flags = XENOLINUX_SPAWN_FLAG_CLOSE_OTHER_FDS |
        XENOLINUX_SPAWN_FLAG_SET_NO_NEW_PRIVS | XENOLINUX_SPAWN_FLAG_RESET_SIGNALS;
    s.exit_signal = SIGCHLD;
    s.cgroup_fd = s.workdir_fd = s.landlock_ruleset_fd = -1;
    s.exec_dir_or_file_fd = AT_FDCWD;
    s.exec_path = "/bin/true";
    s.argv = args;
    s.envp = env;
    return s;
}

int main(int argc, char** argv) {
    if (argc > 1 && strcmp(argv[1], "child-pivot") == 0) {
        /* This helper is exec'd in its own user + private mount namespaces.
         * No mount changes can propagate to the host. */
        char root[] = "/tmp/xenolinux-pivot-XXXXXX";
        assert(mkdtemp(root) != NULL);
        if (mount("tmpfs", root, "tmpfs", MS_NOSUID | MS_NODEV, "size=1m") != 0) {
            assert(rmdir(root) == 0);
            return 77; /* Host policy may forbid user-namespace mounts. */
        }
        char old[128];
        snprintf(old, sizeof(old), "%s/old", root);
        assert(mkdir(old, 0700) == 0);
        xenolinux_spawn_spec nested = base_spec();
        nested.clone_flags = CLONE_NEWNS;
        nested.flags |= XENOLINUX_SPAWN_FLAG_MOUNT_PRIVATE_ROOT | XENOLINUX_SPAWN_FLAG_PIVOT_ROOT;
        nested.new_root_path = root;
        nested.put_old_path = old; /* Original absolute path, not a path in the new root. */
        nested.exec_path = "/missing";
        xenolinux_spawn_result result;
        int rc = xenolinux_spawn(&nested, &result);
        assert(umount2(root, MNT_DETACH) == 0);
        assert(rmdir(root) == 0);
        assert(rc == -ENOENT && result.failed_stage == XENOLINUX_STAGE_EXEC);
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
    s = base_spec();
    s.flags |= XENOLINUX_SPAWN_FLAG_PIVOT_ROOT;
    s.new_root_path = "/unused";
    assert(xl_validate_spec(&s) == EINVAL);
    s = base_spec();
    s.flags |= XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY;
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

    const char* const pivot_args[] = { "/proc/self/exe", "child-pivot", NULL };
    s = base_spec();
    s.clone_flags = CLONE_NEWUSER | CLONE_NEWNS;
    s.flags |= XENOLINUX_SPAWN_FLAG_WRITE_SETGROUPS_DENY |
        XENOLINUX_SPAWN_FLAG_SET_UID_GID | XENOLINUX_SPAWN_FLAG_MOUNT_PRIVATE_ROOT;
    s.uid_map = uid_map; s.uid_map_len = strlen(uid_map);
    s.gid_map = gid_map; s.gid_map_len = strlen(gid_map);
    s.exec_path = "/proc/self/exe"; s.argv = pivot_args;
    rc = xenolinux_spawn(&s, &result);
    if (rc == -EPERM || rc == -EACCES) {
        puts("SKIP: private user-namespace pivot setup denied by host policy.");
    } else {
        assert(rc == 0);
        assert(waitpid(result.pid, &status, 0) == result.pid);
        assert(WIFEXITED(status));
        if (WEXITSTATUS(status) == 77) puts("SKIP: tmpfs mounts denied in user namespace.");
        else assert(WEXITSTATUS(status) == 0);
        close(result.pidfd);
    }
    puts("PASS: native ABI, validation, spawn, exec-failure cleanup and FD remapping.");
    return 0;
}
