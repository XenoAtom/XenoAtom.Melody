// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The disks of the machine, and the only way to prepare one for Melody.</summary>
[MelodyContract("melody.storage", 1, Json = typeof(StorageJson))]
public interface IStorage
{
    /// <summary>Gets the disks.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The disks, sorted by their path.</returns>
    [Idempotent]
    Task<DiskInfo[]> ListDisksAsync(CancellationToken cancellationToken = default);

    /// <summary>Gives the disks now, then each time one of them is added, removed or changed. A slow reader misses some states, but never the last one.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The same as <see cref="ListDisksAsync"/> each time.</returns>
    [Idempotent]
    IAsyncEnumerable<DiskInfo[]> WatchDisksAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Partitions and formats a disk for Melody, or only the data partition of the disk that Melody runs from, when that one is blank. Before it writes, it reads the whole disk or partition: without
    /// <see cref="PrepareOptions.EraseExisting"/>, a single byte that is not zero is enough to leave everything as it is. This can take minutes.
    /// <para>
    /// The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when there is no such disk, with <see cref="JsonRpcErrorCodes.WrongState"/> while another call prepares one, with
    /// <see cref="StorageErrorCodes.DiskProtected"/> when the disk must stay as it is, and with <see cref="StorageErrorCodes.PreparationFailed"/> when a step did not work. The message tells why.
    /// </para>
    /// </summary>
    /// <param name="disk">The disk, from <see cref="DiskInfo.Path"/>.</param>
    /// <param name="options">What is allowed.</param>
    /// <param name="cancellationToken">Ends the stream. The preparation stops before its next step.</param>
    /// <returns>The progress. The last item has the step <see cref="PrepareSteps.Done"/>. Without it, the disk is not ready.</returns>
    [RequiresPermission("prepare", PermissionLevel.Restricted)]
    IAsyncEnumerable<PrepareProgress> PrepareDiskAsync(string disk, PrepareOptions options, CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="IStorage"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class StorageErrorCodes
{
    /// <summary>The disk has data, is in use, or cannot be read completely. Nothing was written to it.</summary>
    public const int DiskProtected = 1;

    /// <summary>A step failed after the first byte was written.</summary>
    public const int PreparationFailed = 2;
}

/// <summary>A disk.</summary>
/// <param name="Path">Its device file, such as <c>/dev/nvme0n1</c>.</param>
/// <param name="Model">What the disk says of itself. It can be empty.</param>
/// <param name="Bytes">Its size.</param>
/// <param name="IsReadOnly">Whether nothing can be written to it.</param>
/// <param name="IsBootDisk">Whether Melody runs from it. It is then never partitioned.</param>
/// <param name="Content">What is on it, one of <see cref="DiskContent"/>. Later versions can have more.</param>
public sealed record DiskInfo(string Path, string Model, long Bytes, bool IsReadOnly, bool IsBootDisk, string Content);

/// <summary>The values of <see cref="DiskInfo.Content"/>.</summary>
public static class DiskContent
{
    /// <summary>
    /// Nothing was found where a partition table or a file system begins. It does not mean that the disk has no data: only <see cref="IStorage.PrepareDiskAsync"/> reads all of it.
    /// </summary>
    public const string Blank = "blank";

    /// <summary>The partitions of Melody.</summary>
    public const string Melody = "melody";

    /// <summary>Something else.</summary>
    public const string Other = "other";

    /// <summary>A partition table with an error, or a disk that cannot be read.</summary>
    public const string Damaged = "damaged";
}

/// <summary>What <see cref="IStorage.PrepareDiskAsync"/> is allowed to do.</summary>
/// <param name="EraseExisting">
/// Whether the data of the disk can be lost. Only a person can decide that, for this one disk. Also with it, a disk stays as it is when Melody runs from it, has a system on it, or cannot read its
/// partition table.
/// </param>
public sealed record PrepareOptions(bool EraseExisting);

/// <summary>How far the preparation of a disk is.</summary>
/// <param name="Step">What it does now, one of <see cref="PrepareSteps"/>. Later versions can have more.</param>
/// <param name="Percent">How much of this step is done, from 0 to 100.</param>
public sealed record PrepareProgress(string Step, int Percent);

/// <summary>The values of <see cref="PrepareProgress.Step"/>.</summary>
public static class PrepareSteps
{
    /// <summary>It reads the disk to find data.</summary>
    public const string Checking = "checking";

    /// <summary>It writes the partition table.</summary>
    public const string Partitioning = "partitioning";

    /// <summary>It creates the file systems.</summary>
    public const string Formatting = "formatting";

    /// <summary>The disk is ready.</summary>
    public const string Done = "done";
}

/// <summary>The types of <see cref="IStorage"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DiskInfo[]))]
[JsonSerializable(typeof(PrepareOptions))]
[JsonSerializable(typeof(PrepareProgress))]
public sealed partial class StorageJson : JsonSerializerContext;
