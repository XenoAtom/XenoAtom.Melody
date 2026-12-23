// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Compiles System from the sources on the machine, with <c>melody.mode=selfhost</c>. This generation works meanwhile.</summary>
/// <remarks>Any thread can use it.</remarks>
internal sealed class SystemCompiler
{
    /// <summary>The only program that the machine compiles.</summary>
    internal const string Target = "XenoAtom.Melody.System";

    private const int MaxLoggedOutput = 512;

    private static readonly TimeSpan s_confirmedInterval = TimeSpan.FromMilliseconds(200);
    private static readonly Logger Log = LogManager.GetLogger("build");

    private readonly string _generationId;
    private readonly GenerationStore _generations;
    private readonly IsolatedBuildWorker _worker;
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
        _worker = new IsolatedBuildWorker(options, generations, runner);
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

            GuestRebuildResult result = await CompileAsync(null, cancellationToken).ConfigureAwait(false);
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
    /// <param name="target">What to compile: <see cref="Target"/>, or <see langword="null"/> for the same.</param>
    /// <param name="cancellationToken">Ends the build. Nothing of it stays.</param>
    /// <returns>The generation of the sources, or why there is none. A failure is also in the log.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    internal async Task<GuestRebuildResult> CompileAsync(string? target, CancellationToken cancellationToken)
    {
        if (target is not (null or Target)) return new GuestRebuildResult(false, _generationId, 0, $"The machine only compiles '{Target}'.");
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        try
        {
            string? generation = await Task.Run(_worker.ComputeGenerationId, cancellationToken).ConfigureAwait(false);
            if (generation is null) return Fail("The machine has no sources.");
            if (generation == _generationId || _generations.IsGenerationDirectoryValid(generation, GenerationStore.SystemFiles))
                return new GuestRebuildResult(true, generation, clock.ElapsedMilliseconds, $"Generation '{generation}' is already there.");

            Log.Info($"Compiling generation '{generation}'.");
            BuildWorkerResult result = await _worker.BuildAndInstallAsync(generation, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded) return Fail(result.Diagnostics);
            Log.Info($"Generation '{generation}' was compiled in {result.DurationMs} ms.");
            return new GuestRebuildResult(true, generation, clock.ElapsedMilliseconds, result.Diagnostics);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Fail(exception.Message);
        }
        finally
        {
            _turn.Release();
        }

        GuestRebuildResult Fail(string output)
        {
            string end = output.Trim();
            Log.Error($"The sources were not compiled: {(end.Length <= MaxLoggedOutput ? end : end[^MaxLoggedOutput..])}");
            return new GuestRebuildResult(false, _generationId, clock.ElapsedMilliseconds, output);
        }
    }
}
