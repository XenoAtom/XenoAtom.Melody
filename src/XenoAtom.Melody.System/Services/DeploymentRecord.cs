// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Logging;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What the next System has to know about the deployments of this boot: the content of <c>/run/melody/deployment.json</c>. It is in memory, so a boot begins without it.</summary>
internal sealed record DeploymentRecord
{
    /// <summary>The name of the file.</summary>
    internal const string FileName = "deployment.json";

    /// <summary>The folder on a machine. It is in memory, so that a boot begins without deployments.</summary>
    internal const string Folder = "/run/melody";

    private const int KnownFormat = 1;
    private const int MaxLength = 64 * 1024;

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    /// <summary>Gets the format of the file.</summary>
    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets the number of the latest deployment of this boot.</summary>
    public int LastNumber { get; init; }

    /// <summary>Gets the latest deployment of a generation, or <see langword="null"/>.</summary>
    public RecordedGeneration? Generation { get; init; }

    /// <summary>Gets whether there was a file that this System could not read, for example because the System before writes another format.</summary>
    [JsonIgnore]
    internal bool IsUnreadable { get; private init; }

    /// <summary>Reads the file. A damaged one must not keep System from starting, so it only costs what it says.</summary>
    /// <param name="folder">The folder of the file.</param>
    /// <param name="uptime">The time since the start of the kernel.</param>
    internal static DeploymentRecord Read(string folder, TimeSpan uptime)
    {
        string path = Path.Combine(folder, FileName);
        try
        {
            if (!File.Exists(path)) return new DeploymentRecord();
            if (new FileInfo(path).Length > MaxLength) throw new InvalidDataException("It is too large.");
            DeploymentRecord? record = JsonSerializer.Deserialize(File.ReadAllBytes(path), DeploymentRecordJson.Default.DeploymentRecord);
            if (record is not { Format: KnownFormat, LastNumber: >= 0 } || record.Generation is { } generation && (generation.Number < 1 || generation.Number > record.LastNumber))
                throw new InvalidDataException("It has values that are not possible.");
            return record;
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            // Nobody can deploy ten times in a second, so such a number is not used yet.
            Log.Error($"{path} cannot be read, so nothing is known about earlier deployments: {exception.Message}");
            return new DeploymentRecord { LastNumber = (int)Math.Min(uptime.TotalSeconds * 10, int.MaxValue / 2), IsUnreadable = true };
        }
    }

    /// <summary>Replaces the file. Whoever reads it sees the old or the new one.</summary>
    /// <param name="folder">The folder of the file.</param>
    /// <exception cref="IOException">The file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be written.</exception>
    internal void Write(string folder)
    {
        string path = Path.Combine(folder, FileName);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(this, DeploymentRecordJson.Default.DeploymentRecord));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>The deployment of a generation, which begins in one System and ends in another one.</summary>
/// <param name="Number">The number of the deployment.</param>
/// <param name="Owner">Who has asked for it.</param>
/// <param name="Id">The new generation.</param>
/// <param name="Previous">The generation that has started it.</param>
/// <param name="Since">When PID 1 was asked for it, as the time since the start of the kernel.</param>
/// <param name="Stage">How far it is.</param>
/// <param name="Error">Why it is undone, or <see langword="null"/>.</param>
internal sealed record RecordedGeneration(int Number, string Owner, string Id, string Previous, TimeSpan Since, GenerationStage Stage, string? Error);

/// <summary>How far the deployment of a generation is.</summary>
internal enum GenerationStage
{
    /// <summary>PID 1 was asked for the new generation. It runs on trial, or has failed.</summary>
    Trial,

    /// <summary>The new generation has asked PID 1 for the previous one.</summary>
    GoingBack,

    /// <summary>The new generation is confirmed.</summary>
    Done,

    /// <summary>Another generation runs again.</summary>
    Undone,
}

/// <summary>The types of <see cref="DeploymentRecord"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DeploymentRecord))]
internal sealed partial class DeploymentRecordJson : JsonSerializerContext;
