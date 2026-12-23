// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The service <c>melody.update</c> without packages and disks: it takes what comes, and says what the test wants.</summary>
internal sealed class FakeUpdate : IUpdate
{
    internal static readonly RequestedRight Listen = new("listen:7000", PermissionLevel.Sensitive, "Other machines can connect to the port 7000", true),
        Memory = new("memory:512", PermissionLevel.Sensitive, "Uses up to 512 MiB of memory", true),
        Network = new("network", PermissionLevel.Normal, "Connects to other machines", false);

    internal FakeUpdate() => Watch = (operation, _) => WatchSuccess(operation);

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

    public Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine was not started from a disk with two copies of the system.");

    public Task<int> InstallImageAsync(ImageFiles image, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RollBackImageAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ConfirmAsync(CancellationToken cancellationToken)
    {
        Confirming = JsonRpcConnection.Current;
        Confirmed.TrySetResult();
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<UpdateState> WatchAsync(int operation, CancellationToken cancellationToken) => Watch(operation, cancellationToken);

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
