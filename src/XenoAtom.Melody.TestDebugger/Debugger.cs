// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;

namespace XenoAtom.Melody.TestDebugger;

/// <summary>The smallest debugger: it attaches to a process of .NET, and lets it go on after each event. The numbers of the methods are those of <c>ICorDebug</c> in <c>cordebug.idl</c>.</summary>
internal sealed unsafe partial class Debugger
{
    private const int StopTimeout = 5000;
    private const int NoInterface = unchecked((int)0x80004002);

    private static void** s_handler;
    private static int s_events;

    /// <summary>The <c>ICorDebugProcess</c>.</summary>
    private void* _process;

    internal string Attach(int process)
    {
        if (_process is not null) throw new InvalidOperationException("The debugger is attached already.");
        void** handles;
        char** names;
        uint count;
        Check(EnumerateCLRs((uint)process, &handles, &names, &count), "find the runtime");
        if (count != 1) throw new InvalidOperationException($"The process {process} has {count} runtimes.");
        char* version = stackalloc char[300];
        uint length;
        Check(CreateVersionStringFromModule((uint)process, names[0], version, 300, &length), "get the version of the runtime");
        void* debug;
        Check(CreateDebuggingInterfaceFromVersionEx(4 /* CorDebugVersion_4_0 */, version, &debug), "load the debugger library of the runtime");
        Check(((delegate* unmanaged<void*, int>)Method(debug, 3))(debug), "initialize the debugger");
        Check(((delegate* unmanaged<void*, void*, int>)Method(debug, 5))(debug, CreateHandler()), "set the handler of the events");
        void* attached;
        Check(((delegate* unmanaged<void*, uint, int, void**, int>)Method(debug, 8))(debug, (uint)process, 0, &attached), "attach");
        _process = attached;

        // The runtime first tells about each module and each thread that it has. Only then it knows that a debugger is there.
        for (int events = -1; events != Volatile.Read(ref s_events) || events == 0; Thread.Sleep(100)) events = Volatile.Read(ref s_events);
        return $"attached to {process}";
    }

    internal string Stop()
    {
        Check(((delegate* unmanaged<void*, uint, int>)Method(Process, 3))(Process, StopTimeout), "stop the process");
        void* threads;
        Check(((delegate* unmanaged<void*, void**, int>)Method(Process, 7))(Process, &threads), "get the threads");
        uint count;
        Check(((delegate* unmanaged<void*, uint*, int>)Method(threads, 6))(threads, &count), "count the threads");
        return $"stopped {count} threads";
    }

    internal string Continue()
    {
        Check(((delegate* unmanaged<void*, int, int>)Method(Process, 4))(Process, 0), "continue");
        return "continued";
    }

    internal string Detach()
    {
        Check(((delegate* unmanaged<void*, uint, int>)Method(Process, 3))(Process, StopTimeout), "stop the process");
        Check(((delegate* unmanaged<void*, int>)Method(Process, 9))(Process), "detach");
        _process = null;
        return "detached";
    }

    internal string Terminate()
    {
        Check(((delegate* unmanaged<void*, uint, int>)Method(Process, 3))(Process, StopTimeout), "stop the process");
        Check(((delegate* unmanaged<void*, uint, int>)Method(Process, 10))(Process, 0), "end the process");
        _process = null;
        return "terminated";
    }

    [LibraryImport("libc", EntryPoint = "_exit")]
    internal static partial void Exit(int code);

    private void* Process => _process is not null ? _process : throw new InvalidOperationException("The debugger is not attached.");

    private static void* Method(void* instance, int number) => (*(void***)instance)[number];

    private static void Check(int result, string action)
    {
        if (result < 0) throw new InvalidOperationException($"It cannot {action}: 0x{result:x8}");
    }

    /// <summary>
    /// Creates an <c>ICorDebugManagedCallback</c> (26 methods) with an <c>ICorDebugManagedCallback2</c> (8 methods). The first argument of each method is a controller, which has to continue.
    /// It is never freed.
    /// </summary>
    private static void* CreateHandler()
    {
        void** first = (void**)NativeMemory.AllocZeroed(3 + 26, (nuint)sizeof(void*)), second = (void**)NativeMemory.AllocZeroed(3 + 8, (nuint)sizeof(void*));
        first[0] = second[0] = (delegate* unmanaged<void*, Guid*, void**, int>)&QueryInterface;
        first[1] = first[2] = second[1] = second[2] = (delegate* unmanaged<void*, uint>)&CountReferences;
        for (int i = 3; i < 3 + 26; i++) first[i] = (delegate* unmanaged<void*, void*, int>)&OnEvent;
        for (int i = 3; i < 3 + 8; i++) second[i] = (delegate* unmanaged<void*, void*, int>)&OnEvent;
        s_handler = (void**)NativeMemory.AllocZeroed(2, (nuint)sizeof(void*));
        s_handler[0] = first;
        s_handler[1] = second;
        return s_handler;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterface(void* self, Guid* id, void** result)
    {
        bool isSecond = *id == new Guid("250E5EEA-DB5C-4C76-B6F3-8C46F12E3203");
        bool isKnown = isSecond || *id == new Guid("3D6F5F60-7538-11D3-8D5B-00104B35E7EF") || *id == new Guid("00000000-0000-0000-C000-000000000046");
        *result = !isKnown ? null : isSecond ? s_handler + 1 : s_handler;
        return isKnown ? 0 : NoInterface;
    }

    [UnmanagedCallersOnly]
    private static uint CountReferences(void* self) => 1;

    [UnmanagedCallersOnly]
    private static int OnEvent(void* self, void* controller)
    {
        Interlocked.Increment(ref s_events);
        return ((delegate* unmanaged<void*, int, int>)Method(controller, 4))(controller, 0);
    }

    [LibraryImport("dbgshim")]
    private static partial int EnumerateCLRs(uint process, void*** handles, char*** names, uint* count);

    [LibraryImport("dbgshim")]
    private static partial int CreateVersionStringFromModule(uint process, char* module, char* buffer, uint size, uint* length);

    [LibraryImport("dbgshim")]
    private static partial int CreateDebuggingInterfaceFromVersionEx(int version, char* name, void** debug);
}
