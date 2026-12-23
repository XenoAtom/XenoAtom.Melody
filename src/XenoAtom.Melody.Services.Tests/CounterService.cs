// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>What the service of the tests offers.</summary>
[MelodyContract("test.counter", 1, Json = typeof(CounterJson), MaxAttachments = 1)]
public interface ICounter
{
    Task<int> AddAsync(int value, CancellationToken cancellationToken = default);

    [RequiresPermission("reset", PermissionLevel.Restricted)]
    Task ResetAsync(CancellationToken cancellationToken = default);

    [Idempotent]
    IAsyncEnumerable<int> WatchAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads the name of a file, or the number of its descriptor on Windows.</summary>
    Task<string> GetNameAsync(OwnedFd file, CancellationToken cancellationToken = default);

    /// <summary>Does something that a test asks for.</summary>
    Task<string> DoAsync(string what, CancellationToken cancellationToken = default);
}

/// <summary>What the service of the tests uses.</summary>
[MelodyContract("test.store", 1, Json = typeof(CounterJson))]
public interface IStore
{
    [Idempotent]
    Task<int> ReadAsync(CancellationToken cancellationToken = default);

    Task WriteAsync(int value, CancellationToken cancellationToken = default);
}

/// <summary>What the service of the tests uses when it is there.</summary>
[MelodyContract("test.names", 2, Json = typeof(CounterJson))]
public interface INames
{
    Task<string> GetAsync(CancellationToken cancellationToken = default);
}

[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
public sealed partial class CounterJson : JsonSerializerContext;

internal sealed class FakeStore : IStore
{
    internal int Value { get; set; }

    internal bool NeverAnswers { get; set; }

    /// <summary>Tells the test that a call has come that never gets an answer.</summary>
    internal SemaphoreSlim Hanging { get; } = new(0);

    public async Task<int> ReadAsync(CancellationToken cancellationToken)
    {
        if (NeverAnswers)
        {
            Hanging.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        return Value;
    }

    public Task WriteAsync(int value, CancellationToken cancellationToken)
    {
        Value = value;
        return Task.CompletedTask;
    }
}

internal sealed class FakeNames : INames
{
    public Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult("a name");
}

[MelodyService("test.counter")]
[SetsCondition("counter.full")]
[UseStateDirectory]
[UseSetting("unit", "What the service counts")]
[UseSetting("language", "The language of the texts", Default = "en")]
internal sealed class CounterService(ServiceContext context, TimeProvider time, IStore store, INames? names) : ICounter, IServiceStart, IServiceStop, IAsyncDisposable
{
    private readonly Watched<int> _count = new(0);
    private readonly TaskCompletionSource _never = new();

    /// <summary>What the service has instead of the kernel in a test.</summary>
    internal string Part { get; init; } = "real";

    /// <summary>Tells the test that "block for the test" has begun.</summary>
    internal static SemaphoreSlim Blocked { get; } = new(0);

    /// <summary>Ends "block for the test".</summary>
    internal static SemaphoreSlim Unblock { get; } = new(0);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _count.Value = await store.ReadAsync(cancellationToken);
        if (_count.Value < 0) throw new InvalidDataException("The store is damaged.");
        context.Log.Info($"started with {_count.Value}");
        context.RunInBackground(_ => LogElsewhereAsync("the background"));
    }

    private async Task LogElsewhereAsync(string origin) => await Task.Run(() => context.Log.Info($"slow work of {origin}"));

    public async Task<int> AddAsync(int value, CancellationToken cancellationToken)
    {
        _count.Value += value;
        await context.SetConditionAsync("counter.full", _count.Value >= 100, cancellationToken);
        return _count.Value;
    }

    public Task ResetAsync(CancellationToken cancellationToken)
    {
        _count.Value = 0;
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<int> WatchAsync(CancellationToken cancellationToken) => _count.WatchAsync(cancellationToken);

    public Task<string> GetNameAsync(OwnedFd file, CancellationToken cancellationToken)
    {
        using (file) return Task.FromResult(GetName(file));
    }

    public async Task<string> DoAsync(string what, CancellationToken cancellationToken)
    {
        switch (what)
        {
            case "count slowly": Thread.Sleep(3); _count.Value++; return "";
            case "counted": return $"{_count.Value}";
            case "count and write much":
                _count.Value++;
                return new string('x', 60_000);
            case "caller": return $"{ServiceCaller.Current.Component} {ServiceCaller.Current.User} {ServiceCaller.Current.HasPermission("test.counter/reset")}";
            case "name": return names is null ? "none" : await names.GetAsync(cancellationToken);
            case "thread": return $"{Thread.CurrentThread.Name} {context.Loop.IsCurrent}";
            case "context": return $"{context.Id} {context.Version} {context.IsDevelopment}";
            case "directory": return context.StateDirectory;
            case "settings": return $"{context.GetSetting("unit") ?? "null"} {context.GetSetting("language") ?? "null"}";
            case "wrong setting": return context.GetSetting("color") ?? "null";
            case "part": return Part;
            case "write": await store.WriteAsync(_count.Value, cancellationToken); return "";
            case "fail": throw new FormatException("not for the caller");
            case "error": throw new JsonRpcException(7, "for the caller");
            case "block": Thread.Sleep(150); return "";
            case "log elsewhere": await LogElsewhereAsync("a call"); return "";
            case "block for the test": Blocked.Release(); Unblock.Wait(CancellationToken.None); return "";
            case "hang": new ManualResetEventSlim().Wait(CancellationToken.None); return "";
            case "hour": await Task.Delay(TimeSpan.FromHours(1), time, cancellationToken); return "over";
            case "wait": await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); return "";
            case "ignore": await _never.Task; return "";
            case "condition":
                // Not a constant, because the analyzer would find it.
                string condition = "counter.empty";
                await context.SetConditionAsync(condition, true, cancellationToken);
                return "";
            case "group":
                Task<int> read;
                Task<string> name;
                using (context.Melody.BeginGroup())
                {
                    read = store.ReadAsync(cancellationToken);
                    name = names!.GetAsync(cancellationToken);
                }
                return $"{await read} {await name}";
            case "open group":
                // The mistake: nothing disposes it.
                context.Melody.BeginGroup();
                return $"{await store.ReadAsync(cancellationToken)}";
            case "open group later":
                await Task.Yield();
                context.Melody.BeginGroup();
                return "";
            case "background":
                context.RunInBackground(async stopping =>
                {
                    await Task.Yield();
                    throw new FormatException($"background {context.Loop.IsCurrent}");
                });
                return "";
            case "void": FailLater(); return "";
            case "program":
                using (var program = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/ls", ["-l", "/proc/self/fd"]) { RedirectStandardOutput = true })!)
                {
                    string descriptors = await program.StandardOutput.ReadToEndAsync(cancellationToken);
                    await program.WaitForExitAsync(cancellationToken);
                    return descriptors;
                }
            case "keep":
                using (OwnedFd file = CreateFile("kept", 1234)) await context.KeepAsync("file", file, cancellationToken);
                return "";
            case "take":
                using (OwnedFd? file = context.TakeDescriptor("file")) return $"{(file is null ? "nothing" : GetName(file))}, then {context.TakeDescriptor("file")?.ToString() ?? "nothing"}";
            default: throw new ArgumentException(what);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Other services can still be called here, and nothing calls this one anymore.
        await store.WriteAsync(_count.Value + 1000, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        context.Log.Info($"disposed");
        return ValueTask.CompletedTask;
    }

    /// <summary>Creates a file. On Windows, it is only the number of a descriptor.</summary>
    internal static OwnedFd CreateFile(string name, int number) => OperatingSystem.IsLinux() ? Files.Create(name) : OwnedFd.CreateForTesting(number, static _ => 0);

    /// <summary>Gets the name of a file, or the number of its descriptor on Windows.</summary>
    internal static string GetName(OwnedFd file) => OperatingSystem.IsLinux() ? Files.GetName(file) : $"{file.DangerousGetRawFd()}";

    private static async void FailLater()
    {
        await Task.Yield();
        throw new FormatException("async void");
    }
}
