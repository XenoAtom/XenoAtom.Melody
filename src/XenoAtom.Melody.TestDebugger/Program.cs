// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;

namespace XenoAtom.Melody.TestDebugger;

/// <summary>
/// Does with a service what a person does in an editor. Each line of its input is a command, and each command has one line as its answer, which begins with <c>error</c> when it did not work.
/// The end of the input ends it, without a word to the service.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        // The libraries of the debugger must never unload while their threads still run.
        NativeLibrary.SetDllImportResolver(typeof(Program).Assembly, static (name, _, _) => name == "dbgshim" ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "libdbgshim.so")) : 0);
        Console.Error.WriteLine($"The debugger starts with [{string.Join(", ", args)}].");
        var debugger = new Debugger();
        while (Console.In.ReadLine() is { } command)
        {
            string answer;
            try
            {
                answer = command switch
                {
                    "processes" => string.Join(' ', GetProcesses()),
                    "attach" => debugger.Attach(GetProcesses().Single(static process => process != Environment.ProcessId)),
                    "stop" => debugger.Stop(),
                    "continue" => debugger.Continue(),
                    "detach" => debugger.Detach(),
                    "terminate" => debugger.Terminate(),
                    _ => $"error: '{command}' is no command",
                };
            }
            catch (Exception exception)
            {
                answer = $"error: {exception.Message.ReplaceLineEndings(" ")}";
            }
            Console.Out.WriteLine(answer);
            Console.Out.Flush();
        }

        // Not Environment.Exit: the native part of the debugger can still have threads.
        Debugger.Exit(0);
        return 0;
    }

    private static int[] GetProcesses() => [.. Directory.GetDirectories("/proc").Select(static path => int.TryParse(Path.GetFileName(path), out int process) ? process : 0).Where(static process => process != 0).Order()];
}
