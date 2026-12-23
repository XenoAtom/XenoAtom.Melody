using System.Runtime.ExceptionServices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// A network of its own (<c>CLONE_NEWNET</c>), which has only the loopback device. It exists as long as this object, or a process or a socket in it.
/// </summary>
/// <remarks>
/// The namespace belongs to a thread, and not to the process. So everything in it happens on a thread of its own that ends afterwards: a thread that has changed its namespace must never go back
/// to the thread pool, where it would open the connections of others in the wrong network.
/// </remarks>
public sealed class NetworkNamespace : IDisposable
{
    private readonly OwnedFd _descriptor;

    private NetworkNamespace(OwnedFd descriptor) => _descriptor = descriptor;

    /// <summary>Creates a namespace, and turns its loopback device on.</summary>
    /// <returns>The namespace.</returns>
    /// <exception cref="LinuxException">The kernel refused it, for example without <c>CAP_SYS_ADMIN</c>.</exception>
    public static NetworkNamespace Create() => new(RunOnThread(static () =>
    {
        LinuxProcess.Unshare(CloneFlags.NewNet).ThrowIfError("create a network namespace");
        RtNetlink.BringUpLoopback().ThrowIfError("turn on the loopback device");
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/proc/thread-self/ns/net"u8, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open the network namespace");
    }));

    /// <summary>
    /// Runs an action in the namespace, and waits for its end. Sockets that it creates, and processes that it starts, belong to the namespace. It must not wait for other threads that also have to
    /// be in it, and not use <c>await</c>.
    /// </summary>
    /// <typeparam name="T">The type of the result.</typeparam>
    /// <param name="action">The action. Its exceptions reach the caller.</param>
    /// <returns>The result of the action.</returns>
    /// <exception cref="LinuxException">The thread cannot join the namespace.</exception>
    /// <exception cref="ObjectDisposedException">This object was disposed.</exception>
    public T Run<T>(Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using FdPin descriptor = _descriptor.Pin();
        return RunOnThread(() =>
        {
            LinuxProcess.SetNs(descriptor.Fd, CloneFlags.NewNet).ThrowIfError("join a network namespace");
            return action();
        });
    }

    /// <inheritdoc />
    public void Dispose() => _descriptor.Dispose();

    private static T RunOnThread<T>(Func<T> action)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception exception)
            {
                error = ExceptionDispatchInfo.Capture(exception);
            }
        }) { IsBackground = true, Name = "network namespace" };
        thread.Start();
        thread.Join();
        error?.Throw();
        return result;
    }
}
