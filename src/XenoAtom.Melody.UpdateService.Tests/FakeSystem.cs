// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Packaging;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>The half of System for <c>melody.update</c>. A test says what each call answers, and sees each call.</summary>
internal sealed class FakePackages : IPackages
{
    public PackagesInfo Info { get; set; } = new(new ImageTrust(), IsDevelopment: true, RunsPackages: true, IsStored: true, []);

    /// <summary>Gets or sets what the package of a check asks for. <see cref="RequestedRight.NeedsAcceptance"/> is computed from what was accepted.</summary>
    public RequestedRight[] Rights { get; set; } = [];

    public List<string> Errors { get; } = [];

    /// <summary>Gets or sets the version of the named package in the image, or <see langword="null"/> when the image does not have it.</summary>
    public string? ImageVersion { get; set; }

    /// <summary>Gets or sets the result of an application, from the set.</summary>
    public Func<PackageSet, DeploymentState> Apply { get; set; } = static set => State(set, DeploymentResult.Done, null);

    /// <summary>Gets or sets a task that each application and each installation on a disk waits for, or <see langword="null"/>.</summary>
    public Task? ApplyGate { get; set; }

    /// <summary>
    /// Gets or sets the code with which an application fails, from the set, or <see langword="null"/>. <see cref="PackagesErrorCodes.Busy"/> comes at once, as when System changes other services;
    /// another code comes after the first state, as from a connection that breaks.
    /// </summary>
    public Func<PackageSet, int?>? FailApply { get; set; }

    public ConcurrentQueue<PackageSet> Checked { get; } = new();

    public ConcurrentQueue<PackageSet> Applied { get; } = new();

    public ConcurrentQueue<(string Package, int User)> DeletedStates { get; } = new();

    public ConcurrentQueue<ImageFiles> WrittenImages { get; } = new();

    public ConcurrentQueue<string> InstalledDisks { get; } = new();

    /// <summary>Gets or sets the warning with which an installation on a disk ends, or <see langword="null"/>.</summary>
    public string? InstallWarning { get; set; }

    public ConcurrentQueue<bool> Trials { get; } = new();

    public int Confirmations;

    /// <summary>Gets or sets the error of the calls that answer at once: the check of a set, the copies, an installation on a disk, a trial and a confirmation. <see langword="null"/> for none.</summary>
    public JsonRpcException? Error { get; set; }

    public static DeploymentState State(PackageSet set, DeploymentResult result, string? error) =>
        new(set.Number, DeploymentKind.Service, $"set {set.Number}", result, result == DeploymentResult.Running ? "starting" : "done", false, error, null, [], null, null);

    public Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken) => Task.FromResult(Info);

    public Task<PackageSetCheck> CheckAsync(PackageSet set, string? package, CancellationToken cancellationToken)
    {
        // As System: it believes nothing of a set that it can check itself.
        if (set.FindProblem() is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The set is not valid: {problem}");
        if (Error is { } error) throw error;
        Checked.Enqueue(set);
        string[] accepted = package is null ? [] : set.Find(package)?.Accepted ?? [];
        RequestedRight[] rights = package is null ? [] : [.. Rights.Select(right => right with { NeedsAcceptance = RightLevels.NeedsAcceptance(new PackageRight(right.Name, right.Level, right.Description), accepted) })];
        return Task.FromResult(new PackageSetCheck(rights, package is null ? null : ImageVersion, [.. Errors]));
    }

    public async IAsyncEnumerable<DeploymentState> ApplyAsync(PackageSet set, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (set.FindProblem() is { } problem) throw new JsonRpcException(PackagesErrorCodes.Refused, $"The set is not valid: {problem}");
        int? failure = FailApply?.Invoke(set);
        if (failure == PackagesErrorCodes.Busy) throw new JsonRpcException(PackagesErrorCodes.Busy, "System changes other services now.");
        Applied.Enqueue(set);
        yield return State(set, DeploymentResult.Running, null);
        if (failure is { } code) throw new JsonRpcException(code, "The connection has broken.");
        if (ApplyGate is { } gate) await gate.WaitAsync(cancellationToken);
        yield return Apply(set);
    }

    public Task DeleteStateAsync(string package, int user, CancellationToken cancellationToken)
    {
        DeletedStates.Enqueue((package, user));
        return Task.CompletedTask;
    }

    public Task<SystemVersions> GetCopiesAsync(CancellationToken cancellationToken) =>
        Error is { } error ? Task.FromException<SystemVersions>(error) : Task.FromResult(new SystemVersions("A", "A", [new SystemVersion("A", true, "1.0.0", "g1"), new SystemVersion("B", false, null, null)], null));

    public async IAsyncEnumerable<CopyProgress> WriteOtherCopyAsync(string imageJson, string? signature, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        WrittenImages.Enqueue(new ImageFiles(imageJson, signature));
        yield return new CopyProgress(UpdateSteps.Writing, 50);
        await Task.Yield();
        yield return new CopyProgress(UpdateSteps.Verifying, 100);
        yield return new CopyProgress(UpdateSteps.Done, 100);
    }

    public async IAsyncEnumerable<CopyProgress> InstallToDiskAsync(string disk, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (Error is { } error) throw error;
        InstalledDisks.Enqueue(disk);
        yield return new CopyProgress(UpdateSteps.Writing, 0);
        if (ApplyGate is { } gate) await gate.WaitAsync(cancellationToken);
        yield return new CopyProgress(UpdateSteps.Verifying, 100);
        yield return new CopyProgress(UpdateSteps.Done, 100) { Warning = InstallWarning };
    }

    public Task TryOtherCopyAsync(bool waitForPc, CancellationToken cancellationToken)
    {
        if (Error is { } error) throw error;
        Trials.Enqueue(waitForPc);
        return Task.CompletedTask;
    }

    public Task ConfirmAsync(CancellationToken cancellationToken)
    {
        if (Error is { } error) throw error;
        Interlocked.Increment(ref Confirmations);
        return Task.CompletedTask;
    }
}

/// <summary>The door for the PC, with the files that a test has sent.</summary>
internal sealed class FakeDevlink(string folder) : IDevlink
{
    private readonly ConcurrentDictionary<int, string> _numbers = new();
    private int _next = 5000;

    public ConcurrentQueue<string> Opened { get; } = new();

    /// <summary>Stores a file, as <c>PUT /files/&lt;sha256&gt;</c> does.</summary>
    /// <returns>Its SHA-256.</returns>
    public string Add(byte[] content)
    {
        string sha256 = TestPackage.Hash(content);
        File.WriteAllBytes(Path.Combine(folder, sha256), content);
        return sha256;
    }

    /// <summary>Reads a descriptor that this door has given, also on Windows, where no kernel copies it.</summary>
    public Stream Open(OwnedFd descriptor) => LinuxRuntimeInfo.IsSupportedLinuxTarget
        ? new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)descriptor.Detach(), ownsHandle: true), FileAccess.Read)
        : File.OpenRead(_numbers[descriptor.DangerousGetRawFd()]);

    public Task<OwnedFd> OpenFileAsync(string sha256, CancellationToken cancellationToken)
    {
        string path = Path.Combine(folder, sha256);
        if (!File.Exists(path)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine does not have the file {sha256}.");
        Opened.Enqueue(sha256);
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget)
            return Task.FromResult(LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open a file of the PC"));
        int number = Interlocked.Increment(ref _next);
        _numbers[number] = path;
        return Task.FromResult(OwnedFd.CreateForTesting(number, static _ => 0));
    }

    public Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<PairedPc[]> ListPcsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddPcAsync(string name, string key, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RemovePcAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<DevlinkSession[]> WatchSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<string[]> GetMissingFilesAsync(string[] hashes, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<DeviceClaim> ClaimAsync(string owner, int minutes, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ReleaseAsync(string owner, CancellationToken cancellationToken) => throw new NotSupportedException();
}
