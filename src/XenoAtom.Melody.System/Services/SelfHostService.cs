// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Offers <c>melody.selfhost</c>: the paired PC changes the sources on the machine and has them compiled. It runs on the loop of <see cref="ServiceManager"/>, and everything slow on other threads.</summary>
/// <param name="compiler">Has the sources and compiles them.</param>
/// <param name="open">Opens a file that the PC has sent.</param>
/// <param name="gate">Lets one change run at a time.</param>
/// <param name="start">Starts a generation in the place of this System. The second argument is who asks for it. It must not wait.</param>
internal sealed class SelfHostService(SystemCompiler compiler, OpenDeployedFile open, ChangeGate gate, Action<string, string> start) : ISelfHost
{
    private static readonly Logger Log = LogManager.GetLogger("build");

    /// <inheritdoc />
    public async IAsyncEnumerable<DeployedFile> ListFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach ((string path, string fullPath) in await ReadAsync(compiler.ListSources, cancellationToken))
        {
            yield return await ReadAsync(() =>
            {
                using FileStream file = File.OpenRead(fullPath);
                return new DeployedFile(path, Convert.ToHexStringLower(SHA256.HashData(file)), file.Length);
            }, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task WriteFilesAsync(DeployedFile[] files, CancellationToken cancellationToken = default)
    {
        if (DeploymentCheck.FindSourceProblem(files) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problem);
        string by = ServiceCaller.Current.Component;
        try
        {
            await compiler.ChangeSourcesAsync(async folder =>
            {
                if (await Task.Run(() => FindConflict(folder, files), cancellationToken) is { } conflict) throw new InvalidDataException(conflict);
                await DeploymentStorage.AddAsync(folder, files, open, cancellationToken);
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or LinuxException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The sources of the machine are as before. {exception.Message}");
        }
        Log.Info($"{by} has written {files.Length} files of the sources.");
    }

    /// <inheritdoc />
    public async Task<RebuildResult> RebuildAsync(CancellationToken cancellationToken = default)
    {
        string by = ServiceCaller.Current.Component;
        RebuildResult result = await compiler.CompileAsync(cancellationToken);
        if (result is not { Succeeded: true, Generation: { } generation } || generation == compiler.GenerationId) return result;

        // The build takes long and changes nothing that runs, so another change can have begun meanwhile. The restart would cut it.
        if (gate.Busy is { } busy) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The generation '{generation}' is compiled, and does not start yet. {busy}");
        start(generation, by);
        return result;
    }

    /// <inheritdoc />
    public Task<SdkTestResult> TestSdkAsync(CancellationToken cancellationToken = default) => compiler.TestSdkAsync(cancellationToken);

    /// <summary>Finds a path that is a file in one version of the sources, and a folder in the other.</summary>
    private static string? FindConflict(string folder, DeployedFile[] files)
    {
        foreach (string path in files.Select(static file => file.Path))
        {
            if (Directory.Exists(Path.Combine(folder, path))) return $"'{path}' is a folder on the machine, so it cannot be a file.";
            for (int end = path.IndexOf('/'); end > 0; end = path.IndexOf('/', end + 1))
            {
                if (File.Exists(Path.Combine(folder, path[..end]))) return $"'{path[..end]}' is a file on the machine, so it cannot be the folder of '{path}'.";
            }
        }
        return null;
    }

    private static async Task<T> ReadAsync<T>(Func<T> read, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(read, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The sources of the machine cannot be read, or somebody changes them now. {exception.Message}");
        }
    }
}
