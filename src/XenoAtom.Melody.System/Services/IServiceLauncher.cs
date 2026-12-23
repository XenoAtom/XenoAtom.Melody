// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Starts the processes of services. The real one calls Linux, and the one of the tests does not.</summary>
internal interface IServiceLauncher
{
    /// <summary>Starts a process of a service. It returns at once, and the service is not ready: the manager then calls <see cref="IMelodyProcess.StartAsync"/>. It is called on the loop of the manager, which is <see cref="SynchronizationContext.Current"/>.</summary>
    /// <param name="service">The service. No other process of it exists.</param>
    /// <param name="attempt">1 for the first process of the service since the machine started, then one more each time.</param>
    /// <param name="development">What development opens in its sandbox, or <see langword="null"/> for a normal start.</param>
    /// <returns>The process.</returns>
    /// <exception cref="Exception">The process cannot be created. Each kind of exception is a failure of the service, and its message is the reason.</exception>
    IServiceProcess Launch(ServiceEntry service, int attempt, DevelopmentLaunch? development);
}

/// <summary>A process of a service. The manager uses it on its loop, and disposes it once after <see cref="Ended"/>. No call of the process may reach System after that, because the next process has the same id of a service.</summary>
internal interface IServiceProcess : IDisposable
{
    /// <summary>Gets the id of the process.</summary>
    int ProcessId { get; }

    /// <summary>Gets what the service gets with <see cref="IMelodyProcess.StartAsync"/>. The descriptors in it belong to the process object.</summary>
    StartInfo StartInfo { get; }

    /// <summary>Gets what the process offers to System, over its descriptor 3.</summary>
    IMelodyProcess Control { get; }

    /// <summary>
    /// Gets a task that ends when the connection behind <see cref="Control"/> has ended, with the reason that the service gave, or <see langword="null"/>. The process can still
    /// exist, for example when it has closed the descriptor or has written nonsense to it.
    /// </summary>
    Task<string?> Disconnected { get; }

    /// <summary>Gets a task that ends when the kernel has removed the process. It never fails.</summary>
    Task<ServiceExit> Ended { get; }

    /// <summary>Gets the way into the sandbox, or <see langword="null"/> for a process that was not started for development.</summary>
    IDevelopmentAccess? Development { get; }

    /// <summary>
    /// Ends the process with <c>SIGABRT</c>, so that a crash report shows where it hangs. The signal is sent twice: .NET catches the first one, restores the default action and
    /// goes on. It returns at once.
    /// </summary>
    void Abort();

    /// <summary>Kills all processes of the group. It returns at once, also when there is nothing left to kill.</summary>
    void Kill();
}

/// <summary>The way into the sandbox of a process that was started for development. Everything is on the loop of the manager. The caller disposes each descriptor.</summary>
internal interface IDevelopmentAccess
{
    /// <summary>Gets whether the process was started with Hot Reload.</summary>
    bool HasHotReload { get; }

    /// <summary>Waits for the next connection of the agent of Hot Reload. Only one caller waits at a time.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The connection, or <see langword="null"/> when the process has ended.</returns>
    Task<OwnedFd?> AcceptHotReloadAsync(CancellationToken cancellationToken);

    /// <summary>Connects to the socket on which .NET listens for profilers.</summary>
    /// <returns>The connection.</returns>
    /// <exception cref="LinuxException">The process has no such socket yet, has ended, or takes no connection.</exception>
    /// <exception cref="ObjectDisposedException">The process has ended.</exception>
    OwnedFd ConnectDiagnostics();

    /// <summary>Starts a debugger beside the process.</summary>
    /// <param name="launch">The debugger.</param>
    /// <returns>The debugger. The caller disposes it.</returns>
    /// <exception cref="LinuxException">The kernel refused a step, or the program is not one that this machine can start.</exception>
    /// <exception cref="IOException">The group of the debugger cannot be set up.</exception>
    /// <exception cref="UnauthorizedAccessException">The group of the debugger cannot be changed.</exception>
    /// <exception cref="TimeoutException">An earlier debugger of this service cannot be ended.</exception>
    /// <exception cref="ObjectDisposedException">The process has ended.</exception>
    IDebuggerProcess StartDebugger(DebuggerLaunch launch);
}

/// <summary>A debugger beside a service. Everything is on the loop of the manager.</summary>
internal interface IDebuggerProcess : IDisposable
{
    /// <summary>Gets the id of the process.</summary>
    int ProcessId { get; }

    /// <summary>Gets a task that ends when the other side has closed the connection, also when the debugger does not read. It never fails.</summary>
    Task Disconnected { get; }

    /// <summary>Gets a task that ends when the debugger has ended, and nothing is left of what it has started, with the beginning of its standard error output. It never fails.</summary>
    Task<string> Ended { get; }

    /// <summary>Gives the standard input and output of the debugger to the caller.</summary>
    /// <exception cref="InvalidOperationException">Somebody has it already.</exception>
    OwnedFd TakeConnection();

    /// <summary>Kills the debugger and all that it has started. It returns at once.</summary>
    void Kill();
}

/// <summary>How a process has ended.</summary>
/// <param name="ExitCode">What <c>Main</c> has returned, or <see langword="null"/> when a signal has ended it.</param>
/// <param name="Signal">The number of the signal, or <see langword="null"/>.</param>
/// <param name="HasUsedAllMemory">Whether the kernel has sent the signal because the service has reached its memory limit.</param>
internal readonly record struct ServiceExit(int? ExitCode, int? Signal, bool HasUsedAllMemory = false)
{
    /// <summary>Gets a part of a sentence, such as <c>was ended by the signal 6 (SIGABRT)</c>.</summary>
    public override string ToString() => HasUsedAllMemory ? "was killed by the kernel, because the service has reached its memory limit" : Signal is { } signal ? $"was ended by the signal {signal}{GetName(signal)}" : ExitCode is { } code ? $"has ended with the exit code {code}" : "has ended";

    private static string GetName(int signal) => signal switch
    {
        4 => " (SIGILL)",
        5 => " (SIGTRAP)",
        6 => " (SIGABRT)",
        7 => " (SIGBUS)",
        8 => " (SIGFPE)",
        9 => " (SIGKILL)",
        11 => " (SIGSEGV)",
        15 => " (SIGTERM)",
        24 => " (SIGXCPU)",
        31 => " (SIGSYS)",
        _ => string.Empty,
    };
}

/// <summary>Why a service was started, for <c>ServiceExplanation</c>. They are texts, because later versions have more, and a client that was compiled before must still read the answer.</summary>
internal static class StartReason
{
    /// <summary>It belongs to the target.</summary>
    internal const string Boot = "boot";

    /// <summary>A client has called it, or another service waits for a condition that it sets.</summary>
    internal const string Demand = "demand";

    /// <summary>Somebody has asked for it.</summary>
    internal const string Hand = "hand";
}
