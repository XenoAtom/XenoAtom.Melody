// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>Writes what a service logs to the output of its test.</summary>
/// <param name="write">Gets each line, or <see langword="null"/> for the console.</param>
internal sealed class TestOutput(Action<string>? write)
{
    // The log is global to the process, but several tests can run at the same time. This tells which one it is, also in the work that a service gives to other threads.
    private static readonly AsyncLocal<TestOutput?> s_current = new();
    private static readonly Lock s_startGate = new();

    // A test framework finds the test of a console line with an AsyncLocal, which the thread of the service does not have.
    private readonly ExecutionContext? _context = ExecutionContext.Capture();

    /// <summary>Starts a loop. What its callbacks log, and the work that they start, goes to this output.</summary>
    internal ServiceLoop StartLoop(string name)
    {
        lock (s_startGate)
        {
            if (!LogManager.IsInitialized)
            {
                var config = new LogManagerConfig();
                config.RootLogger.MinimumLevel = LogLevel.Debug;
                config.RootLogger.Writers.Add(new Writer());
                LogManager.Initialize(config);
            }
        }
        return ServiceLoop.Start(name, Follow);
    }

    /// <summary>Sends what the caller logs from now on to this output, with all that it starts.</summary>
    internal void Follow() => s_current.Value = this;

    internal void Write(LogLevel level, string logger, string text, string? exception)
    {
        string line = $"[{level.ToShortString()}] [{logger}] {text}";
        if (!string.IsNullOrEmpty(exception)) line += Environment.NewLine + exception;
        if (write is not null) write(line);
        else if (_context is null) Console.WriteLine(line);
        else ExecutionContext.Run(_context, static line => Console.WriteLine((string)line!), line);
    }

    private sealed class Writer : LogWriter
    {
        protected override void Log(LogMessage message)
        {
            s_current.Value?.Write(message.Level, message.LoggerName.ToString(), message.Text.ToString(), message.ExceptionText?.ToString());
        }
    }
}
