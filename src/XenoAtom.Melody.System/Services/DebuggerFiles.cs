// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The files of the debuggers that run, each one in a folder of its own.</summary>
/// <param name="folder">The folder for all of them, <c>/run/melody/debugger</c>. It is a file system in memory without <c>noexec</c>, and somebody else mounts it.</param>
/// <param name="open">Opens a file that the PC has sent.</param>
/// <remarks>It is used on the loop, and works with the file system on other threads.</remarks>
internal sealed class DebuggerFiles(string folder, OpenDeployedFile open)
{
    /// <summary>The name of the folder below the one of System.</summary>
    internal const string FolderName = "debugger";

    private const int MaxListLength = 1024 * 1024;

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private int _last;

    /// <summary>Copies the files of a debugger.</summary>
    /// <param name="start">The debugger, which <see cref="DeploymentCheck"/> has checked.</param>
    /// <param name="cancellationToken">Stops the copy, of which nothing stays then.</param>
    /// <returns>The folder, for <see cref="RemoveAsync"/>.</returns>
    /// <exception cref="JsonRpcException">The list is not on the machine (<see cref="JsonRpcErrorCodes.NotFound"/>), or something in it or in a file is wrong (<see cref="JsonRpcErrorCodes.InvalidParams"/>).</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    internal async Task<string> AddAsync(DebuggerStart start, CancellationToken cancellationToken)
    {
        DeployedFile[] files = await ReadListAsync(start.Files, cancellationToken);
        if (DeploymentCheck.FindDebuggerFileProblem(start.Program, files) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problem);
        string own = $"{folder}/{++_last}";
        _used.Add(own);
        try
        {
            // Only a System that has ended leaves something.
            await CleanAsync();
            await DeploymentStorage.WriteAsync(own, files, open, DeploymentStorage.ProgramMode, cancellationToken);
            return own;
        }
        catch (Exception exception)
        {
            await RemoveAsync(own);
            if (exception is InvalidDataException or IOException or UnauthorizedAccessException) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The debugger cannot be copied. {exception.Message}", exception);
            throw;
        }
    }

    /// <summary>Deletes the files of a debugger that has ended. What cannot be deleted only takes memory.</summary>
    /// <param name="own">The result of <see cref="AddAsync"/>.</param>
    internal Task RemoveAsync(string own)
    {
        _used.Remove(own);
        return CleanAsync();
    }

    private Task CleanAsync()
    {
        string[] used = [.. _used.Select(static path => Path.GetFileName(path))];
        return Task.Run(() =>
        {
            foreach (string path in Directory.Exists(folder) ? Directory.GetDirectories(folder) : [])
            {
                if (used.Contains(Path.GetFileName(path))) continue;
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (DirectoryNotFoundException)
                {
                    // Another debugger has ended at the same moment.
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Warn($"{path} cannot be deleted: {exception.Message}");
                }
            }
        });
    }

    private async Task<DeployedFile[]> ReadListAsync(string sha256, CancellationToken cancellationToken)
    {
        await using Stream stream = await open(sha256, cancellationToken);
        byte[] content = await Task.Run(() =>
        {
            using var reader = new BinaryReader(stream);
            return reader.ReadBytes(MaxListLength + 1);
        }, cancellationToken);
        if (content.Length > MaxListLength) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The list of the files of a debugger can have {MaxListLength} bytes.");
        if (Convert.ToHexStringLower(SHA256.HashData(content)) != sha256) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The list of the files of the debugger has another SHA-256 than the request says. Send it to the machine again.");
        try
        {
            return JsonSerializer.Deserialize(content, TunnelJson.Default.DeployedFileArray) ?? [];
        }
        catch (JsonException exception)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The list of the files of the debugger is not valid: {exception.Message}", exception);
        }
    }
}
