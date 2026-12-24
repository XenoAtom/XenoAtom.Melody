// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Contracts;

/// <summary>Compiles the system on the machine itself, from its own copy of the source. System offers it, only in a development image and with <c>melody.mode=selfhost</c>.</summary>
[MelodyContract("melody.selfhost", 1, Json = typeof(SelfHostJson))]
public interface ISelfHost
{
    /// <summary>Gives the files of the source that the machine has, one after the other. When the connection breaks, the stream fails, and the caller starts again from the first file.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The files, sorted by their path.</returns>
    [RequiresPermission("change", PermissionLevel.Development)]
    IAsyncEnumerable<DeployedFile> ListFilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Writes files of the source, all or none. They have to be on the machine already, which <see cref="IDevlink.GetMissingFilesAsync"/> tells. A machine without the source gets its folder.</summary>
    /// <param name="files">The files. Their paths are below the folder of the source.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when all files are written.</returns>
    [RequiresPermission("change", PermissionLevel.Development)]
    [Deadline(120)]
    Task WriteFilesAsync(DeployedFile[] files, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compiles the system. When that works, the machine continues with the new generation. The call fails with <see cref="JsonRpcErrorCodes.WrongState"/> when the new generation cannot start yet,
    /// because System changes something else.
    /// </summary>
    /// <param name="cancellationToken">Cancels the build.</param>
    /// <returns>What happened.</returns>
    [RequiresPermission("change", PermissionLevel.Development)]
    [Deadline(900)]
    Task<RebuildResult> RebuildAsync(CancellationToken cancellationToken = default);

    /// <summary>Compiles a small program with the SDK of the machine, and runs it. It needs no source and changes nothing, so it tells whether <see cref="RebuildAsync"/> fails because of the SDK. It waits until a build has ended.</summary>
    /// <param name="cancellationToken">Cancels the test.</param>
    /// <returns>What happened.</returns>
    [RequiresPermission("change", PermissionLevel.Development)]
    [Deadline(900)]
    Task<SdkTestResult> TestSdkAsync(CancellationToken cancellationToken = default);
}

/// <summary>What a build on the machine did.</summary>
/// <param name="Succeeded">Whether it worked.</param>
/// <param name="Generation">The new generation, or <see langword="null"/>.</param>
/// <param name="Duration">How long it took.</param>
/// <param name="Output">The end of the output of the build: at most 16 KiB, and less when they do not fit into one message.</param>
public sealed record RebuildResult(bool Succeeded, string? Generation, TimeSpan Duration, string Output);

/// <summary>What <see cref="ISelfHost.TestSdkAsync"/> has found.</summary>
/// <param name="Succeeded">Whether the program was compiled and has run.</param>
/// <param name="Duration">How long it took.</param>
/// <param name="Output">The end of what the SDK and the program have written, as in <see cref="RebuildResult.Output"/>.</param>
public sealed record SdkTestResult(bool Succeeded, TimeSpan Duration, string Output);

/// <summary>The types of <see cref="ISelfHost"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DeployedFile))]
[JsonSerializable(typeof(DeployedFile[]))]
[JsonSerializable(typeof(RebuildResult))]
[JsonSerializable(typeof(SdkTestResult))]
public sealed partial class SelfHostJson : JsonSerializerContext;
