// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Compiles System from the sources on the machine, with <c>melody.mode=selfhost</c>, and tests the SDK that does it. This generation works meanwhile.</summary>
/// <remarks>Any thread can use it.</remarks>
internal sealed class SystemCompiler
{
    /// <summary>How much of the output a result has.</summary>
    internal const int MaxOutputBytes = 16 * 1024;

    private const int MaxLoggedOutput = 512;

    private static readonly TimeSpan s_confirmedInterval = TimeSpan.FromMilliseconds(200);
    private static readonly Logger Log = LogManager.GetLogger("build");

    private readonly string _generationId;
    private readonly GenerationStore _generations;
    private readonly string _sources;
    private readonly IsolatedBuildWorker _worker;

    // Whoever compiles or changes the sources has it.
    private readonly SemaphoreSlim _turn = new(1);

    /// <summary>Creates the object.</summary>
    /// <param name="generationId">The generation of this process.</param>
    /// <param name="generations">Gets the new generation.</param>
    /// <param name="options">Where the sources and the SDK are.</param>
    /// <param name="runner">Runs the SDK, or <see langword="null"/> for a process without any right.</param>
    internal SystemCompiler(string generationId, GenerationStore generations, BuildWorkerOptions options, IBuildProcessRunner? runner = null)
    {
        _generationId = generationId;
        _generations = generations;
        _sources = options.SourceDirectory;
        _worker = new IsolatedBuildWorker(options, generations, runner);
    }

    /// <summary>Gets the generation of this process.</summary>
    internal string GenerationId => _generationId;

    /// <summary>Lists the files of the sources. It reads the disk.</summary>
    /// <returns>The files, sorted by their relative path. There are none when the machine has no sources.</returns>
    /// <exception cref="IOException">The sources cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The sources contain a link.</exception>
    internal List<(string RelativePath, string FullPath)> ListSources() => Directory.Exists(_sources) ? GenerationStore.ListSourceFiles(_sources) : [];

    /// <summary>Changes the sources, all or nothing. A machine without sources gets the folder.</summary>
    /// <param name="write">Writes into a copy of the folder. It is called on the loop of the caller, if that has one.</param>
    /// <param name="cancellationToken">Ends the change. The sources are as before then.</param>
    /// <returns>A task that ends when the sources are changed.</returns>
    /// <exception cref="JsonRpcException">The sources are in use.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The sources contain a link.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal async Task ChangeSourcesAsync(Func<string, Task> write, CancellationToken cancellationToken)
    {
        // A build takes longer than a caller waits.
        if (!_turn.Wait(0, cancellationToken)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine compiles its sources, or somebody else changes them. Try again when that has ended.");
        try
        {
            SourceTreeTransaction transaction = await Task.Run(() => new SourceTreeTransaction(_sources, cancellationToken), cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await write(transaction.Folder);
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Run(transaction.Commit, CancellationToken.None);
            }
            finally
            {
                await Task.Run(transaction.Dispose, CancellationToken.None);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>
    /// Compares the sources with this generation. When they have changed, it compiles them and starts the result, as soon as this generation is
    /// confirmed: PID 1 comes back to it when the new one fails. What the machine has already left once does not start again by itself.
    /// </summary>
    /// <param name="isConfirmed">Gets whether this generation is confirmed.</param>
    /// <param name="start">Starts a generation.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>A task that never fails. A problem is in the log.</returns>
    internal async Task CompileChangesAsync(Func<bool> isConfirmed, Action<string> start, CancellationToken cancellationToken)
    {
        try
        {
            string? wanted = await Task.Run(_worker.ComputeGenerationId, cancellationToken).ConfigureAwait(false);
            if (wanted is null || wanted == _generationId)
            {
                Log.Info(wanted is null ? "The machine has no sources, so this generation stays." : "This generation has the sources of the machine.");
                return;
            }

            if (_generations.LoadBootRecord(out _).RejectedGenerationId == wanted)
            {
                Log.Warn($"The sources give generation '{wanted}', which the machine has left because it failed or because somebody went back. It starts when the sources change, or when somebody asks for it.");
                return;
            }

            RebuildResult result = await CompileAsync(cancellationToken).ConfigureAwait(false);
            if (result is not { Succeeded: true, Generation: { } generation }) return;
            while (!isConfirmed()) await Task.Delay(s_confirmedInterval, cancellationToken).ConfigureAwait(false);
            start(generation);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Error(exception, "The sources cannot be compared with this generation.");
        }
    }

    /// <summary>Compiles the sources, unless their generation is already there. One build runs after the other.</summary>
    /// <param name="cancellationToken">Ends the build. Nothing of it stays.</param>
    /// <returns>The generation of the sources, or why there is none. A failure is also in the log.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal async Task<RebuildResult> CompileAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        try
        {
            string? generation = await Task.Run(_worker.ComputeGenerationId, cancellationToken).ConfigureAwait(false);
            if (generation is null) return Fail("The machine has no sources.");
            if (generation == _generationId || _generations.IsGenerationDirectoryValid(generation, GenerationStore.SystemFiles))
                return new RebuildResult(true, generation, clock.Elapsed, $"Generation '{generation}' is already there.");

            Log.Info($"Compiling generation '{generation}'.");
            BuildWorkerResult result = await _worker.BuildAndInstallAsync(generation, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded) return Fail(result.Diagnostics);
            Log.Info($"Generation '{generation}' was compiled in {result.DurationMs} ms.");
            return new RebuildResult(true, generation, clock.Elapsed, KeepEnd(result.Diagnostics));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Fail(exception.Message);
        }
        finally
        {
            _turn.Release();
        }

        RebuildResult Fail(string output)
        {
            string end = output.Trim();
            Log.Error($"The sources were not compiled: {(end.Length <= MaxLoggedOutput ? end : end[^MaxLoggedOutput..])}");
            return new RebuildResult(false, null, clock.Elapsed, KeepEnd(output));
        }
    }

    /// <summary>Compiles a small program with the SDK and runs it. A build runs before or after it.</summary>
    /// <param name="cancellationToken">Ends the test.</param>
    /// <returns>Whether the SDK works, or why it does not.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal async Task<SdkTestResult> TestSdkAsync(CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        try
        {
            (bool succeeded, string output) = await _worker.TestSdkAsync(cancellationToken).ConfigureAwait(false);
            return new SdkTestResult(succeeded, clock.Elapsed, KeepEnd(output));
        }
        finally
        {
            _turn.Release();
        }
    }

    // The errors are at the end.
    private static string KeepEnd(string output)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(output);
        int start = Math.Max(0, bytes.Length - MaxOutputBytes);

        // Not in the middle of a character.
        while (start > 0 && start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++;
        string end = start == 0 ? output : Encoding.UTF8.GetString(bytes.AsSpan(start));
        // Escaping can turn one byte into six. Leave room for the result fields and the JSON-RPC envelope.
        return end[JsonTextLimit.GetFittingStart(end, 60 * 1024)..];
    }
}
