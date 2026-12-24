// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>
/// The service <c>melody.update</c> without packages and disks: it takes what comes, and says what the test wants. After an order to start the other copy, all connections break, and then the machine is
/// what <see cref="AfterRestart"/> makes of it.
/// </summary>
internal sealed class FakeUpdate : IUpdate
{
    internal static readonly RequestedRight Listen = new("listen:7000", PermissionLevel.Sensitive, "Other machines can connect to the port 7000", true),
        Memory = new("memory:512", PermissionLevel.Sensitive, "Uses up to 512 MiB of memory", true),
        Network = new("network", PermissionLevel.Normal, "Connects to other machines", false);

    /// <summary>A machine that runs its first image. The other copy is empty.</summary>
    internal static readonly SystemVersions FirstImage = new("A", "A", [new("A", true, "0.1.0", "os-1"), new("B", false, null, null)], null);

    private const string InstallImage = "install the image";

    private readonly HashSet<int> _forgotten = [];

    internal FakeUpdate() => Watch = (operation, token) => Calls[operation - 1] == InstallImage ? WatchImage(operation, tellsRestart: true, token) : WatchSuccess(operation);

    /// <summary>Gets or sets the copies of the system, or <see langword="null"/> for a machine without a disk with two copies.</summary>
    internal SystemVersions? System { get; set; }

    /// <summary>Gets or sets what breaks all connections, as <see cref="PairedMachine.RestartAsync"/> does.</summary>
    internal Func<Task> Restart { get; set; } = static () => Task.CompletedTask;

    /// <summary>Gets what lets the machine restart. A real one needs some time for it, in which the last states reach the PC. Here, they have when the PC asks for the copies.</summary>
    internal TaskCompletionSource Seen { get; private set; } = new();

    /// <summary>Gets the end of the last restart.</summary>
    internal Task Restarted { get; private set; } = Task.CompletedTask;

    /// <summary>Gets or sets what the machine is after the order to start the other copy. By default the other copy runs, and waits for the PC.</summary>
    internal Func<SystemVersions, SystemVersions> AfterRestart { get; set; } = static system => system with { Running = system.LastTrial!.Copy };

    /// <summary>Gets or sets how the trial ends after the confirmation. By default the new copy works, and becomes the default.</summary>
    internal Func<SystemVersions, SystemVersions> AfterConfirmation { get; set; } = static system => system with { Default = system.Running, LastTrial = null };

    /// <summary>Gets or sets how many confirmations have no effect, because the new copy does not wait for one yet.</summary>
    internal int EarlyConfirmations { get; set; }

    internal int Confirmations { get; private set; }

    /// <summary>Gets the image that was installed last.</summary>
    internal ImageFiles? Image { get; private set; }

    /// <summary>Gets the calls that change something, with their arguments.</summary>
    internal List<string> Calls { get; } = [];

    /// <summary>Gets or sets what each call throws that changes or checks something, or <see langword="null"/>.</summary>
    internal JsonRpcException? Refusal { get; set; }

    internal PackageCheck Check { get; set; } = new("sample.clock", "1.2.0", null, "pc", [Network], []);

    internal InstalledPackage[] Packages { get; set; } = [];

    internal Func<int, CancellationToken, IAsyncEnumerable<UpdateState>> Watch { get; set; }

    internal TaskCompletionSource Confirmed { get; } = new();

    /// <summary>Gets the connection over which the last confirmation has come.</summary>
    internal JsonRpcConnection? Confirming { get; private set; }

    internal static UpdateState Create(int operation, DeploymentResult result, string step, int percent = 0) => new(operation, "install sample.clock 1.2.0", result, step, percent, false, null);

    public Task<InstalledPackage[]> ListPackagesAsync(CancellationToken cancellationToken) => Task.FromResult(Packages);

    public Task<PackageCheck> CheckPackageAsync(string sha256, CancellationToken cancellationToken) => Refusal is null ? Task.FromResult(Check) : throw Refusal;

    public Task<int> InstallPackageAsync(string sha256, string[] accepted, CancellationToken cancellationToken) => Start($"install {sha256} [{string.Join(' ', accepted)}]");

    public Task<int> RemovePackageAsync(string package, bool deleteState, CancellationToken cancellationToken) => Start($"remove {package}{(deleteState ? " with its data" : "")}");

    public Task<int> UndoAsync(CancellationToken cancellationToken) => Start("undo");

    public Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken)
    {
        Seen.TrySetResult();
        return Task.FromResult(System ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine was not started from a disk with two copies of the system."));
    }

    public Task<int> InstallImageAsync(ImageFiles image, CancellationToken cancellationToken)
    {
        Image = image;
        Seen = new TaskCompletionSource();
        return Start(InstallImage);
    }

    public Task<int> InstallToDiskAsync(string disk, CancellationToken cancellationToken) => Start($"install the system on {disk}");

    public async Task RollBackImageAsync(CancellationToken cancellationToken)
    {
        await Start("roll back");
        Seen.TrySetResult();
        TryOtherCopy();
        await Task.Delay(Timeout.Infinite, cancellationToken); // The restart is faster than the answer.
    }

    public Task ConfirmAsync(CancellationToken cancellationToken)
    {
        Confirming = JsonRpcConnection.Current;
        Confirmed.TrySetResult();
        if (++Confirmations > EarlyConfirmations && System?.LastTrial is { HasFailed: false } trial) System = AfterConfirmation(System with { LastTrial = trial with { WaitsForPc = false } });
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<UpdateState> WatchAsync(int operation, CancellationToken cancellationToken) =>
        _forgotten.Contains(operation) ? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The service does not know the operation {operation}.") : Watch(operation, cancellationToken);

    /// <summary>Forgets all operations, as after a new start of the service.</summary>
    internal void Forget() => _forgotten.UnionWith(Enumerable.Range(1, Calls.Count));

    /// <summary>Orders the start of the other copy.</summary>
    internal void TryOtherCopy()
    {
        string other = System!.Running == "A" ? "B" : "A";
        System = System with { LastTrial = new SystemVersionTrial(other, "os-2", DateTimeOffset.UtcNow, false, true) };
        Restarted = Task.Run(async () =>
        {
            await Seen.Task;
            Forget();
            await Restart();
            System = AfterRestart(System);
        });
    }

    /// <summary>Writes the other copy, and restarts.</summary>
    /// <param name="operation">The operation.</param>
    /// <param name="tellsRestart">Whether the last state reaches the PC before the restart.</param>
    /// <param name="cancellationToken">The end of the connection.</param>
    internal async IAsyncEnumerable<UpdateState> WatchImage(int operation, bool tellsRestart, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return Create(operation, DeploymentResult.Running, UpdateSteps.Checking);
        yield return Create(operation, DeploymentResult.Running, UpdateSteps.Writing, 50);
        yield return Create(operation, DeploymentResult.Running, UpdateSteps.Verifying);
        System = System! with { Copies = [.. System.Copies.Select(copy => copy.Copy == System.Running ? copy : copy with { CanStart = true, Version = "0.2.0", Generation = "os-2" })] };
        TryOtherCopy();
        if (tellsRestart) yield return Create(operation, DeploymentResult.Done, UpdateSteps.Restarting, 100) with { NeedsConfirmation = true };
        else await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    /// <summary>Creates what the builder writes, with a small content.</summary>
    /// <param name="parent">Where to create the folder.</param>
    /// <returns>The folder.</returns>
    internal static string CreateImage(string parent, string commandLine = "quiet")
    {
        string folder = Directory.CreateDirectory(Path.Combine(parent, "image")).FullName;
        SystemImageFile Write(string name, int length)
        {
            byte[] content = RandomNumberGenerator.GetBytes(length);
            File.WriteAllBytes(Path.Combine(folder, name), content);
            return SystemImageFile.FromBytes(content);
        }
        var info = new SystemImageInfo(SystemImageInfo.CurrentFormat, "0.2.0", "os-2", "x64", commandLine, Write(SystemImageInfo.OsFileName, 300_000), Write(SystemDiskLayout.KernelFileName, 1000), Write(SystemDiskLayout.InitramfsFileName, 2000));
        File.WriteAllText(Path.Combine(folder, SystemDiskLayout.ImageInfoFileName), $"{Encoding.UTF8.GetString(info.ToJson())}\n \n"); // The signature covers these bytes, also the strange end.
        return folder;
    }

    /// <summary>The number of an operation is the number of calls until then.</summary>
    private Task<int> Start(string call)
    {
        if (Refusal is not null) throw Refusal;
        Calls.Add(call);
        return Task.FromResult(Calls.Count);
    }

    private static async IAsyncEnumerable<UpdateState> WatchSuccess(int operation)
    {
        yield return Create(operation, DeploymentResult.Running, UpdateSteps.Checking);
        await Task.Yield();
        yield return Create(operation, DeploymentResult.Running, UpdateSteps.Extracting, 40);
        await Task.Yield();
        yield return Create(operation, DeploymentResult.Done, UpdateSteps.Done, 100);
    }
}
