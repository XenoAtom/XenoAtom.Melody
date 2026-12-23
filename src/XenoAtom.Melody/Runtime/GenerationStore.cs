// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Durable atomic boot state of one image of the system, persisted in the supervisor-owned generations directory
/// (<c>/melody/bin</c>), see <see cref="GenerationStore.BootRecordPath"/>. How many attempts a generation has belongs to the boot
/// (<c>melody.max_attempts</c>), not to this record.
/// </summary>
public sealed class BootRecord
{
    /// <summary>Gets or sets the boot record schema version (currently 1).</summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>Gets or sets the last confirmed healthy OS generation ID.</summary>
    public string? ConfirmedGenerationId { get; set; }

    /// <summary>Gets or sets the newly staged generation ID awaiting readiness confirmation.</summary>
    public string? PendingGenerationId { get; set; }

    /// <summary>Gets or sets the prior confirmed generation ID kept for automatic rollback.</summary>
    public string? PreviousGenerationId { get; set; }

    /// <summary>
    /// Gets or sets the generation that the machine has left last, because it failed or because somebody went back to an earlier one. Only
    /// somebody who asks for it starts it again.
    /// </summary>
    public string? RejectedGenerationId { get; set; }

    /// <summary>Gets or sets the number of launch attempts made for <see cref="PendingGenerationId"/>.</summary>
    public int PendingAttempts { get; set; }

    /// <summary>Gets or sets the number of failures in a row of <see cref="ConfirmedGenerationId"/>.</summary>
    public int ConfirmedFailures { get; set; }

    /// <summary>Gets or sets how many boots in a row have ended before the system worked, with the one that runs now. See <see cref="GenerationStore.BeginBoot"/>.</summary>
    public int UnfinishedBoots { get; set; }

    /// <summary>Gets or sets the most recent diagnostic failure reason, if any.</summary>
    public string? LastFailureReason { get; set; }

    /// <summary>Gets or sets the UTC timestamp of the last durable update.</summary>
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Inputs contributing to a deterministic frozen source-tree generation identity hash.
/// </summary>
public sealed class SourceIdentityInputs
{
    /// <summary>Gets or sets the root directory of the Melody guest source tree (e.g. <c>/melody/src</c>).</summary>
    public required string SourceRoot { get; init; }

    /// <summary>Gets or sets the pinned .NET SDK version string.</summary>
    public string SdkVersion { get; set; } = string.Empty;

    /// <summary>Gets or sets the target runtime identifier (e.g. <c>linux-musl-x64</c>).</summary>
    public string TargetRid { get; set; } = string.Empty;

    /// <summary>Gets or sets normalized build options (MSBuild properties, configuration, etc.).</summary>
    public IReadOnlyDictionary<string, string> BuildOptions { get; set; } = new Dictionary<string, string>();

    /// <summary>Gets or sets optional extra lockfile or manifest paths outside <see cref="SourceRoot"/> to hash.</summary>
    public IReadOnlyList<string> AdditionalInputFiles { get; set; } = [];
}

/// <summary>
/// Decision produced by <see cref="GenerationStore.SelectGenerationToLaunch"/>.
/// </summary>
/// <param name="GenerationId">The selected immutable generation ID, or <see langword="null"/> when entering recovery.</param>
/// <param name="GenerationDirectory">Full directory path (<c>gen-&lt;id&gt;</c>), or <see langword="null"/> when entering recovery.</param>
/// <param name="IsPending">Whether the selected generation is an unconfirmed pending candidate.</param>
/// <param name="IsRollback">Whether selection rolled back from a failed pending or confirmed generation.</param>
/// <param name="EnterRecovery">Whether no healthy generation exists and PID 1 must enter serial recovery.</param>
/// <param name="Reason">Human-readable decision summary for serial/ring logs.</param>
public sealed record GenerationLaunchDecision(
    string? GenerationId,
    string? GenerationDirectory,
    bool IsPending,
    bool IsRollback,
    bool EnterRecovery,
    string Reason);

/// <summary>
/// Manages supervisor-owned immutable OS generations (<c>gen-&lt;id&gt;</c>), deterministic source identity
/// hashing, staged output validation + <c>fsync</c> installation, atomic boot record persistence,
/// and bounded automatic rollback decisions.
/// </summary>
/// <remarks>
/// The read-only image contains one generation, which is started from there. The store has only those that were added to a running
/// image, and one boot record per image: a generation never runs on the runtime of another image.
/// </remarks>
public sealed class GenerationStore
{
    /// <summary>Filename of the boot record for an image without a generation. The one of an image also has the id of its generation.</summary>
    public const string BootRecordFileName = "boot-record.json";

    /// <summary>Directory prefix for immutable generation directories.</summary>
    public const string GenerationPrefix = "gen-";

    /// <summary>Gets the files that System needs to start. A generation without one of them is not complete.</summary>
    public static IReadOnlyList<string> SystemFiles { get; } = ["XenoAtom.Melody.System.dll", "XenoAtom.Melody.System.runtimeconfig.json", "XenoAtom.Melody.System.deps.json"];

    /// <summary>The empty file with which System marks a folder that a PC has deployed: a generation, or its shared framework.</summary>
    internal const string DeployedFileName = ".deployed";

    /// <summary>The folders below the sources that do not belong to them: what a build writes, and what belongs to other tools. The PC leaves out the same ones when it sends sources.</summary>
    internal static readonly FrozenSet<string> ExcludedSourceDirs = FrozenSet.Create(StringComparer.OrdinalIgnoreCase, "bin", "obj", "TestResults", ".git", ".vs", ".idea", ".alta", ".melody-cache");

    private readonly string _rootDirectory;
    private string? _imageGenerationDirectory;

    // The generation that somebody has asked for since this process has started. PID 1 has one store for the whole boot.
    private string? _askedFor;

    /// <summary>
    /// Initializes a new <see cref="GenerationStore"/> rooted at <paramref name="rootDirectory"/> (normally <c>/melody/bin</c>).
    /// </summary>
    /// <param name="rootDirectory">Supervisor-owned directory containing the boot records and <c>gen-*</c> directories.</param>
    /// <param name="maxAttempts">How many times a generation is launched before rollback (clamped to 1..10).</param>
    public GenerationStore(string rootDirectory, int maxAttempts = BootConfig.DefaultMaxAttempts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        MaxAttempts = Math.Clamp(maxAttempts, 1, 10);
    }

    /// <summary>Gets the supervisor-owned root directory path.</summary>
    public string RootDirectory => _rootDirectory;

    /// <summary>Gets how many times a generation is launched before rollback.</summary>
    public int MaxAttempts { get; }

    /// <summary>Gets the id of the generation inside the image that runs, or <see langword="null"/> before <see cref="UseImage"/>.</summary>
    public string? ImageGenerationId { get; private set; }

    /// <summary>Gets the folder with the shared frameworks that a generation manifest is verified against.</summary>
    internal string SharedFrameworksRoot { get; init; } = MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot;

    /// <summary>Gets the full path to the boot record of the image that runs: <c>boot-record.&lt;id of its generation&gt;.json</c>.</summary>
    public string BootRecordPath => Path.Combine(_rootDirectory, GetBootRecordFileName(ImageGenerationId));

    private static string GetBootRecordFileName(string? imageGenerationId) =>
        imageGenerationId is null ? BootRecordFileName : $"boot-record.{imageGenerationId}.json";

    /// <summary>
    /// Finds the generation inside the read-only image that runs. It is launched from there, and it is what remains when all others fail.
    /// </summary>
    /// <param name="imageDirectory">The directory of the image with its <c>gen-*</c> directory. Without one, only generations that were added to <see cref="RootDirectory"/> can start.</param>
    /// <exception cref="InvalidDataException">The image has several generations, or one with an invalid id.</exception>
    public void UseImage(string imageDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageDirectory);
        string[] generations = Directory.Exists(imageDirectory) ? Directory.GetDirectories(imageDirectory, GenerationPrefix + "*") : [];
        if (generations.Length == 0) return;
        string id = Path.GetFileName(generations[0])[GenerationPrefix.Length..];
        if (generations.Length > 1 || !IsValidGenerationId(id)) throw new InvalidDataException($"'{imageDirectory}' must contain one generation.");
        (ImageGenerationId, _imageGenerationDirectory) = (id, Path.GetFullPath(generations[0]));
    }

    /// <summary>Gets the full directory path for <paramref name="generationId"/>.</summary>
    /// <param name="generationId">Validated generation identifier.</param>
    /// <returns>The full path <c>&lt;RootDirectory&gt;/gen-&lt;generationId&gt;</c>, or the directory inside the image for its own generation.</returns>
    public string GetGenerationDirectory(string generationId)
    {
        ValidateGenerationId(generationId);
        return generationId == ImageGenerationId ? _imageGenerationDirectory! : Path.Combine(_rootDirectory, GenerationPrefix + generationId);
    }

    /// <summary>
    /// Computes a deterministic SHA-256 generation identifier over a frozen source tree plus SDK,
    /// target RID, build options, lockfiles, and manifests. Rejects symlinks inside the source tree.
    /// </summary>
    /// <param name="inputs">The source identity inputs.</param>
    /// <returns>A 32-character lowercase hex generation identifier (truncated SHA-256 prefix for compact directory names) or full 64-char hex.</returns>
    /// <exception cref="DirectoryNotFoundException">Thrown when <see cref="SourceIdentityInputs.SourceRoot"/> does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when a symlink/reparse point is detected inside the source tree.</exception>
    public static string ComputeSourceIdentity(SourceIdentityInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputs.SourceRoot);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendTaggedString(hash, "sdk", inputs.SdkVersion ?? string.Empty);
        AppendTaggedString(hash, "rid", inputs.TargetRid ?? string.Empty);

        if (inputs.BuildOptions is not null)
        {
            foreach (KeyValuePair<string, string> kv in inputs.BuildOptions.OrderBy(static k => k.Key, StringComparer.Ordinal))
            {
                AppendTaggedString(hash, "opt:" + kv.Key, kv.Value ?? string.Empty);
            }
        }

        foreach ((string relPath, string fullPath) in ListSourceFiles(inputs.SourceRoot))
        {
            AppendTaggedString(hash, "file", relPath);
            AppendFileContents(hash, fullPath);
        }

        if (inputs.AdditionalInputFiles is not null)
        {
            var extraNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (string extraPath in inputs.AdditionalInputFiles.OrderBy(static p => p, StringComparer.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(extraPath))
                {
                    continue;
                }

                string full = Path.GetFullPath(extraPath);
                if (!extraNames.Add(Path.GetFileName(full)))
                    throw new InvalidDataException("Additional identity inputs must have distinct filenames.");
                if (!File.Exists(full))
                {
                    throw new FileNotFoundException($"Additional build identity input not found: '{full}'.", full);
                }

                RejectSymlink(new FileInfo(full), full);
                AppendTaggedString(hash, "extra", Path.GetFileName(full));
                AppendFileContents(hash, full);
            }
        }

        byte[] digest = hash.GetHashAndReset();
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>
    /// Validates staged build outputs, flushes every staged file and directory to disk,
    /// and atomically installs them into supervisor-owned <c>gen-&lt;generationId&gt;</c>.
    /// </summary>
    /// <param name="generationId">Target generation identifier.</param>
    /// <param name="stagedDirectory">Temporary directory on the same filesystem containing staged build output.</param>
    /// <param name="requiredRelativeFiles">Required files (for example <c>XenoAtom.Melody.System.dll</c>) that must exist and be non-empty.</param>
    /// <returns>The installed immutable generation directory path.</returns>
    /// <exception cref="InvalidDataException">Thrown when required files are missing, empty, or contain symlinks.</exception>
    public string StageAndInstallGeneration(
        string generationId,
        string stagedDirectory,
        IReadOnlyList<string> requiredRelativeFiles)
    {
        ValidateGenerationId(generationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stagedDirectory);
        ArgumentNullException.ThrowIfNull(requiredRelativeFiles);

        string fullStaged = Path.GetFullPath(stagedDirectory);
        if (!Directory.Exists(fullStaged))
        {
            throw new DirectoryNotFoundException($"Staged generation directory does not exist: '{fullStaged}'.");
        }

        using var root = OpenOrCreateRoot();
        using var stagedParent = new SecureDirectory(Path.GetDirectoryName(fullStaged)!);
        string stagedPath = Path.Combine(stagedParent.AccessPath, Path.GetFileName(fullStaged));
        ValidateStagedTree(fullStaged, requiredRelativeFiles);
        FlushDirectoryTree(fullStaged);

        string targetDir = GetGenerationDirectory(generationId);
        if (string.Equals(fullStaged, targetDir, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return targetDir;
        string targetPath = Path.Combine(root.AccessPath, GenerationPrefix + generationId);
        if (Directory.Exists(targetPath))
        {
            // An identical content-addressed generation already exists and was previously installed;
            // validate that it still has all required files and clean up redundant staging.
            if (IsGenerationDirectoryValid(generationId, requiredRelativeFiles))
            {
                try
                {
                    Directory.Delete(stagedPath, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of duplicate staged directory.
                }

                return targetDir;
            }

            // Existing target was incomplete; replace cleanly via backup removal.
            string brokenBackup = targetPath + ".broken." + Guid.NewGuid().ToString("N");
            Directory.Move(targetPath, brokenBackup);
            try
            {
                Directory.Move(stagedPath, targetPath);
                root.Flush();
            }
            catch
            {
                if (!Directory.Exists(targetPath) && Directory.Exists(brokenBackup))
                {
                    Directory.Move(brokenBackup, targetPath);
                }

                throw;
            }

            try
            {
                Directory.Delete(brokenBackup, recursive: true);
            }
            catch
            {
            }

            return targetDir;
        }

        Directory.Move(stagedPath, targetPath);
        root.Flush();
        return targetDir;
    }

    /// <summary>
    /// Checks whether a generation directory exists and contains all required non-empty regular files.
    /// </summary>
    public bool IsGenerationDirectoryValid(string? generationId, IReadOnlyList<string>? requiredRelativeFiles = null)
    {
        if (string.IsNullOrWhiteSpace(generationId) || !IsValidGenerationId(generationId))
        {
            return false;
        }

        string dir = GetGenerationDirectory(generationId);
        if (!Directory.Exists(dir))
        {
            return false;
        }

        try
        {
            ValidateStagedTree(dir, requiredRelativeFiles ?? []);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Loads the boot record of the image that runs. If the file does not exist or is corrupted/unreadable,
    /// returns the record of a new image, whose own generation is the confirmed one (with <paramref name="wasCorrupted"/> set when
    /// corruption occurred), so PID 1 never panics on storage corruption.
    /// </summary>
    public BootRecord LoadBootRecord(out bool wasCorrupted)
    {
        BootRecord? record = ReadBootRecord(BootRecordPath, out string? corruption);
        wasCorrupted = corruption is not null;
        return record ?? new BootRecord { ConfirmedGenerationId = ImageGenerationId, LastFailureReason = corruption };
    }

    private static BootRecord? ReadBootRecord(string path, out string? corruption)
    {
        corruption = null;
        if (!File.Exists(path)) return null;
        string name = Path.GetFileName(path);
        try
        {
            using var file = SecureDirectory.OpenReadPath(path);
            if (file.Length > 64 * 1024) throw new InvalidDataException("Boot record exceeds its size limit.");
            using var reader = new StreamReader(file, Encoding.UTF8);
            string json = reader.ReadToEnd();
            BootRecord? record = JsonSerializer.Deserialize(json, MelodyJsonContext.Default.BootRecord);
            if (record is null || record.SchemaVersion != 1)
            {
                corruption = $"{name} failed schema validation.";
                return null;
            }

            if ((record.ConfirmedGenerationId is not null && !IsValidGenerationId(record.ConfirmedGenerationId)) ||
                (record.PendingGenerationId is not null && !IsValidGenerationId(record.PendingGenerationId)) ||
                (record.PreviousGenerationId is not null && !IsValidGenerationId(record.PreviousGenerationId)) ||
                (record.RejectedGenerationId is not null && !IsValidGenerationId(record.RejectedGenerationId)))
            {
                corruption = $"{name} contained invalid generation identifiers.";
                return null;
            }

            if (record.PendingAttempts < 0)
            {
                record.PendingAttempts = 0;
            }

            if (record.ConfirmedFailures < 0)
            {
                record.ConfirmedFailures = 0;
            }

            if (record.UnfinishedBoots < 0)
            {
                record.UnfinishedBoots = 0;
            }

            return record;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or LinuxException)
        {
            corruption = $"Corrupted {name}: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Atomically persists <paramref name="record"/> to <see cref="BootRecordPath"/> via write-temp + fsync + atomic rename + directory fsync.
    /// </summary>
    /// <param name="record">The boot record to persist.</param>
    public void SaveBootRecordAtomic(BootRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var root = OpenOrCreateRoot();

        record.SchemaVersion = 1;
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;

        root.WriteAtomically(GetBootRecordFileName(ImageGenerationId), JsonSerializer.SerializeToUtf8Bytes(record, MelodyJsonContext.Default.BootRecord));
    }

    /// <summary>
    /// Makes a generation the next one, because somebody asks for it. It gets all <see cref="MaxAttempts"/> again, and when it fails, the
    /// confirmed one follows. A new one that asks for itself before it has worked gets no more of them, because it could do so for ever.
    /// </summary>
    /// <param name="generationId">The generation.</param>
    /// <param name="requiredRelativeFiles">Optional list of required files inside the generation directory.</param>
    /// <returns><see langword="false"/> when it is not there or not complete. Nothing is written then.</returns>
    public bool TryStartNext(string generationId, IReadOnlyList<string>? requiredRelativeFiles = null)
    {
        if (!IsGenerationDirectoryValid(generationId, requiredRelativeFiles)) return false;
        BootRecord record = LoadBootRecord(out _);
        bool isConfirmed = record.ConfirmedGenerationId == generationId;
        if (record.PendingGenerationId != generationId || _askedFor != generationId) record.PendingAttempts = 0;
        record.PendingGenerationId = isConfirmed ? null : generationId;
        if (isConfirmed) record.ConfirmedFailures = 0;
        record.UnfinishedBoots = 0;
        record.LastFailureReason = null;
        SaveBootRecordAtomic(record);
        _askedFor = generationId;
        return true;
    }

    /// <summary>
    /// Selects the next immutable generation to launch according to the durable boot record,
    /// incrementing attempt counters and performing automatic rollback when retries are exhausted.
    /// </summary>
    /// <remarks>
    /// A deployed generation is only pending in the boot in which somebody has asked for it. The PC had to confirm it, and after a power cut or
    /// a restart by the watchdog nobody knows about that any more.
    /// </remarks>
    /// <param name="requiredRelativeFiles">Optional list of required files inside the generation directory.</param>
    /// <returns>A <see cref="GenerationLaunchDecision"/> describing which generation to run or whether to enter recovery.</returns>
    public GenerationLaunchDecision SelectGenerationToLaunch(IReadOnlyList<string>? requiredRelativeFiles = null)
    {
        BootRecord record = LoadBootRecord(out bool corrupted);
        bool dirty = false;
        bool rolledBack = false;

        // 1. Try PendingGenerationId if present and within retry budget.
        if (!string.IsNullOrEmpty(record.PendingGenerationId))
        {
            bool validPending = IsGenerationDirectoryValid(record.PendingGenerationId, requiredRelativeFiles);
            bool isFromEarlierBoot = record.PendingGenerationId != _askedFor && IsDeployed(record.PendingGenerationId);
            if (validPending && !isFromEarlierBoot && record.PendingAttempts < MaxAttempts)
            {
                record.PendingAttempts++;
                SaveBootRecordAtomic(record);
                return new GenerationLaunchDecision(
                    record.PendingGenerationId,
                    GetGenerationDirectory(record.PendingGenerationId),
                    IsPending: true,
                    IsRollback: false,
                    EnterRecovery: false,
                    Reason: $"Launching pending generation '{record.PendingGenerationId}' (attempt {record.PendingAttempts}/{MaxAttempts}).");
            }

            // Pending generation exhausted retries or is missing -> roll back.
            string failedPending = record.PendingGenerationId;
            record.PendingGenerationId = null;
            record.RejectedGenerationId = failedPending;
            record.PendingAttempts = 0;
            record.LastFailureReason =
                !validPending ? $"Pending generation '{failedPending}' directory is missing or invalid; rolling back."
                : isFromEarlierBoot ? $"Deployed generation '{failedPending}' was not confirmed before the machine restarted; rolling back."
                : $"Pending generation '{failedPending}' exceeded max attempts ({MaxAttempts}); rolling back.";
            dirty = true;
            rolledBack = true;
        }

        // 2. Try ConfirmedGenerationId if present, valid, and not exhausted by repeated crashes.
        if (!string.IsNullOrEmpty(record.ConfirmedGenerationId) &&
            record.ConfirmedFailures < MaxAttempts &&
            IsGenerationDirectoryValid(record.ConfirmedGenerationId, requiredRelativeFiles))
        {
            if (dirty)
            {
                SaveBootRecordAtomic(record);
            }

            return new GenerationLaunchDecision(
                record.ConfirmedGenerationId,
                GetGenerationDirectory(record.ConfirmedGenerationId),
                IsPending: false,
                IsRollback: rolledBack,
                EnterRecovery: false,
                Reason: rolledBack
                    ? $"Rolled back to confirmed generation '{record.ConfirmedGenerationId}'."
                    : $"Launching confirmed generation '{record.ConfirmedGenerationId}'.");
        }

        // 3. Go back if the confirmed generation is missing or repeatedly crashed.
        if (FindPreviousGeneration(record, requiredRelativeFiles) is { } previous)
        {
            record.RejectedGenerationId = record.ConfirmedGenerationId;
            record.ConfirmedGenerationId = previous;
            record.ConfirmedFailures = 0;
            record.PreviousGenerationId = null;
            record.LastFailureReason ??= $"Rolled back to previous generation '{previous}'.";
            SaveBootRecordAtomic(record);

            return new GenerationLaunchDecision(
                previous,
                GetGenerationDirectory(previous),
                IsPending: false,
                IsRollback: true,
                EnterRecovery: false,
                Reason: $"Rolled back to previous known-good generation '{previous}'.");
        }

        if (dirty)
        {
            SaveBootRecordAtomic(record);
        }

        string recoveryReason = corrupted
            ? $"Boot record was corrupted and no healthy generation is available ({record.LastFailureReason})."
            : record.LastFailureReason ?? "No healthy generation exists.";

        return new GenerationLaunchDecision(
            GenerationId: null,
            GenerationDirectory: null,
            IsPending: false,
            IsRollback: rolledBack,
            EnterRecovery: true,
            Reason: recoveryReason);
    }

    /// <summary>
    /// Durably confirms <paramref name="generationId"/> after Stage 2 signals readiness before its deadline.
    /// Promotes a pending generation to confirmed and retains the prior confirmed generation as <see cref="BootRecord.PreviousGenerationId"/>.
    /// </summary>
    public BootRecord ConfirmActiveGeneration(string generationId)
    {
        ValidateGenerationId(generationId);
        BootRecord record = LoadBootRecord(out _);
        record.UnfinishedBoots = 0;
        if (record.RejectedGenerationId == generationId) record.RejectedGenerationId = null;

        if (string.Equals(record.PendingGenerationId, generationId, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(record.ConfirmedGenerationId) &&
                !string.Equals(record.ConfirmedGenerationId, generationId, StringComparison.Ordinal))
            {
                record.PreviousGenerationId = record.ConfirmedGenerationId;
            }

            record.ConfirmedGenerationId = generationId;
            record.PendingGenerationId = null;
            record.PendingAttempts = 0;
            record.ConfirmedFailures = 0;
            record.LastFailureReason = null;
        }
        else if (string.Equals(record.ConfirmedGenerationId, generationId, StringComparison.Ordinal))
        {
            // Readiness alone is not proof of sustained health. Resetting here lets
            // a generation that repeatedly signals ready then crashes retry forever. ForgetFailures does it.
            record.LastFailureReason = null;
        }
        else
        {
            if (!string.IsNullOrEmpty(record.ConfirmedGenerationId))
            {
                record.PreviousGenerationId = record.ConfirmedGenerationId;
            }

            record.ConfirmedGenerationId = generationId;
            record.ConfirmedFailures = 0;
            record.LastFailureReason = null;
        }

        SaveBootRecordAtomic(record);
        return record;
    }

    /// <summary>
    /// Records a launch crash or readiness timeout for <paramref name="generationId"/>.
    /// </summary>
    public BootRecord RecordLaunchFailure(string generationId, string reason)
    {
        ValidateGenerationId(generationId);
        BootRecord record = LoadBootRecord(out _);
        record.LastFailureReason = string.IsNullOrWhiteSpace(reason) ? "Unknown launch failure." : reason;

        if (string.Equals(record.PendingGenerationId, generationId, StringComparison.Ordinal))
        {
            // Attempt count was incremented in SelectGenerationToLaunch; ensure at least 1 recorded.
            if (record.PendingAttempts == 0)
            {
                record.PendingAttempts = 1;
            }
        }
        else if (string.Equals(record.ConfirmedGenerationId, generationId, StringComparison.Ordinal))
        {
            record.ConfirmedFailures = (int)Math.Min(int.MaxValue, (long)record.ConfirmedFailures + 1);
        }

        SaveBootRecordAtomic(record);
        return record;
    }

    /// <summary>
    /// Ends a row of failures, because a generation ran well or a person asks for another attempt. It gets all <see cref="MaxAttempts"/> again.
    /// </summary>
    /// <returns><see langword="false"/> when there was no failure. Nothing is written then.</returns>
    public bool ForgetFailures()
    {
        BootRecord record = LoadBootRecord(out _);
        if (record is { ConfirmedFailures: 0, PendingAttempts: 0, UnfinishedBoots: 0 }) return false;
        record.ConfirmedFailures = 0;
        record.PendingAttempts = 0;
        record.UnfinishedBoots = 0;
        SaveBootRecordAtomic(record);
        return true;
    }

    /// <summary>
    /// Counts a boot that does not work yet. When it ends without a trace, as after a hang of the kernel, only this number tells it to the next one.
    /// </summary>
    /// <returns>How many boots in a row have ended before the system worked.</returns>
    public int BeginBoot()
    {
        BootRecord record = LoadBootRecord(out _);
        int before = record.UnfinishedBoots;
        record.UnfinishedBoots = (int)Math.Min(int.MaxValue, (long)before + 1);
        SaveBootRecordAtomic(record);
        return before;
    }

    /// <summary>Stops counting this boot, although the system does not work: somebody can use the machine, or ends it. Those before it still count.</summary>
    /// <param name="before">What <see cref="BeginBoot"/> has returned.</param>
    public void EndBoot(int before)
    {
        BootRecord record = LoadBootRecord(out _);
        if (record.UnfinishedBoots <= before) return;
        record.UnfinishedBoots = before;
        SaveBootRecordAtomic(record);
    }

    /// <summary>
    /// Explicitly requests a rollback to the generation before, at last to the one inside the image (for example from the recovery console).
    /// </summary>
    /// <returns><see langword="true"/> if a rollback target existed and was promoted; otherwise <see langword="false"/>.</returns>
    public bool TryForceRollback(IReadOnlyList<string>? requiredRelativeFiles = null)
    {
        BootRecord record = LoadBootRecord(out _);
        record.UnfinishedBoots = 0;
        if (!string.IsNullOrEmpty(record.PendingGenerationId))
        {
            record.RejectedGenerationId = record.PendingGenerationId;
            record.PendingGenerationId = null;
            record.PendingAttempts = 0;
            record.LastFailureReason = "Manual rollback requested.";
            SaveBootRecordAtomic(record);
            return IsGenerationDirectoryValid(record.ConfirmedGenerationId, requiredRelativeFiles) ||
                   FindPreviousGeneration(record, requiredRelativeFiles) is not null;
        }

        if (FindPreviousGeneration(record, requiredRelativeFiles) is { } previous)
        {
            record.RejectedGenerationId = record.ConfirmedGenerationId;
            record.ConfirmedGenerationId = previous;
            record.PreviousGenerationId = null;
            record.ConfirmedFailures = 0;
            record.LastFailureReason = "Manual rollback to previous generation.";
            SaveBootRecordAtomic(record);
            return true;
        }

        return false;
    }

    /// <summary>Gets the generation that PID 1 starts when a deployed one, which runs on trial, does not work.</summary>
    /// <param name="running">The generation that runs.</param>
    /// <returns>The confirmed generation, or <see langword="null"/> when <paramref name="running"/> is confirmed itself, was so before that one, or was not deployed.</returns>
    internal string? FindGenerationBeforeTrial(string running)
    {
        BootRecord record = LoadBootRecord(out _);
        return record.ConfirmedGenerationId != running && record.PreviousGenerationId != running && IsDeployed(running) ? record.ConfirmedGenerationId : null;
    }

    private bool IsDeployed(string generationId) => File.Exists(Path.Combine(GetGenerationDirectory(generationId), DeployedFileName));

    // Each step back forgets the generation it leaves, so the one inside the image is never left for another.
    private string? FindPreviousGeneration(BootRecord record, IReadOnlyList<string>? requiredRelativeFiles)
    {
        return IsPrevious(record.PreviousGenerationId) ? record.PreviousGenerationId : IsPrevious(ImageGenerationId) ? ImageGenerationId : null;

        bool IsPrevious(string? id) =>
            !string.Equals(id, record.ConfirmedGenerationId, StringComparison.Ordinal) && IsGenerationDirectoryValid(id, requiredRelativeFiles);
    }

    /// <summary>
    /// Deletes the boot records of images that no copy of the system contains any more, with the generations that were added to them.
    /// The image that runs is always kept.
    /// </summary>
    /// <param name="imageGenerationIds">The ids of the generations inside the images that are still there.</param>
    /// <exception cref="IOException">A record or a generation could not be deleted. The next call tries again.</exception>
    /// <exception cref="LinuxException">The disk did not take the deletions.</exception>
    public void ForgetOtherImages(IReadOnlyCollection<string> imageGenerationIds)
    {
        ArgumentNullException.ThrowIfNull(imageGenerationIds);
        if (!Directory.Exists(_rootDirectory)) return;
        using var root = OpenOrCreateRoot();
        string[] kept = [GetBootRecordFileName(ImageGenerationId), .. imageGenerationIds.Select(GetBootRecordFileName)];
        string[] records = [.. Directory.GetFiles(root.AccessPath, "boot-record*.json").Select(path => Path.GetFileName(path))];
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in records.Except(kept)) added.UnionWith(ReadRecordedGenerations(name, withRejected: true, out _));
        foreach (string name in records.Intersect(kept)) added.ExceptWith(ReadRecordedGenerations(name, withRejected: true, out _));

        // The records last: without them, nobody would find these generations again.
        foreach (string id in added)
        {
            string directory = Path.Combine(root.AccessPath, GenerationPrefix + id);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        foreach (string name in records.Except(kept)) File.Delete(Path.Combine(root.AccessPath, name));

        // Otherwise a power cut could bring a record back, and with it the failures of an image that was written again since.
        root.Flush();
    }

    /// <summary>Gets the generations that a boot record can start, of any image on the disk. Nobody may delete them.</summary>
    /// <returns>Their ids, or <see langword="null"/> when a record cannot be read, so nobody knows them all.</returns>
    internal HashSet<string>? FindRecordedGenerations()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (ImageGenerationId is { } image) ids.Add(image);
        foreach (string path in Directory.Exists(_rootDirectory) ? Directory.GetFiles(_rootDirectory, "boot-record*.json") : [])
        {
            ids.UnionWith(ReadRecordedGenerations(Path.GetFileName(path), withRejected: false, out bool isDamaged));
            if (isDamaged) return null;
        }
        return ids;
    }

    private IEnumerable<string> ReadRecordedGenerations(string recordName, bool withRejected, out bool isDamaged)
    {
        // Not through the access path of the folder: it is a link on Linux, which the safe reader refuses.
        BootRecord? record = ReadBootRecord(Path.Combine(_rootDirectory, recordName), out string? corruption);
        isDamaged = corruption is not null;
        return new[] { record?.ConfirmedGenerationId, record?.PendingGenerationId, record?.PreviousGenerationId, withRejected ? record?.RejectedGenerationId : null }.OfType<string>();
    }

    /// <summary>
    /// Validates that <paramref name="generationId"/> contains only safe ASCII identifier characters.
    /// </summary>
    public static bool IsValidGenerationId(string? generationId)
    {
        if (string.IsNullOrWhiteSpace(generationId) || generationId.Length > 64)
        {
            return false;
        }

        for (int i = 0; i < generationId.Length; i++)
        {
            char c = generationId[i];
            bool ok = (c is >= 'a' and <= 'z') ||
                      (c is >= 'A' and <= 'Z') ||
                      (c is >= '0' and <= '9') ||
                      c is '-' or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateGenerationId(string generationId)
    {
        if (!IsValidGenerationId(generationId))
        {
            throw new ArgumentException($"Invalid generation ID '{generationId}'. Expected 1..64 ASCII alphanumeric, '-', or '_' characters.", nameof(generationId));
        }
    }

    private SecureDirectory OpenOrCreateRoot()
    {
        string parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_rootDirectory))
            ?? throw new UnauthorizedAccessException("Generation store must not be a filesystem root.");
        using var parent = new SecureDirectory(parentPath);
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_rootDirectory));
        Directory.CreateDirectory(Path.Combine(parent.AccessPath, name));
        return parent.OpenDirectory(name);
    }

    private void ValidateStagedTree(string stagedRoot, IReadOnlyList<string> requiredRelativeFiles)
    {
        using var root = new SecureDirectory(stagedRoot);
        ValidateTree(root);
        string canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagedRoot)) + Path.DirectorySeparatorChar;

        foreach (string req in requiredRelativeFiles)
        {
            if (string.IsNullOrWhiteSpace(req) || Path.IsPathRooted(req) || req.Contains("..", StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Invalid required staged file path '{req}'.");
            }

            string candidate = Path.GetFullPath(Path.Combine(stagedRoot, req.Replace('/', Path.DirectorySeparatorChar)));
            if (!candidate.StartsWith(canonicalRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Required staged file '{req}' escapes staging directory.");
            }

            using var file = SecureDirectory.OpenReadPath(candidate);
            if (file.Length == 0)
            {
                throw new InvalidDataException($"Required staged output file '{req}' is missing or empty.");
            }
        }

        // If the generation carries a cryptographic integrity manifest, verify every file and its pinned shared framework.
        string manifestCandidate = Path.Combine(stagedRoot, MelodySharedFrameworkInfo.GenerationManifestFileName);
        if (File.Exists(manifestCandidate))
        {
            using var manifestStream = SecureDirectory.OpenReadPath(manifestCandidate);
            using var reader = new StreamReader(manifestStream);
            MelodyGenerationManifest manifest = MelodyGenerationManifest.Parse(reader.ReadToEnd());
            manifest.VerifyIntegrity(stagedRoot, SharedFrameworksRoot);
        }
    }

    /// <summary>Waits until the disk has everything in a folder, also the content of the files.</summary>
    /// <exception cref="UnauthorizedAccessException">The folder contains a link.</exception>
    /// <exception cref="LinuxException">The disk did not take it.</exception>
    internal static void FlushDirectoryTree(string directory)
    {
        using var root = new SecureDirectory(directory);
        ValidateTree(root);

        // Once for everything. A disk needs some milliseconds each time, and the sources of the system have more than 600 files.
        root.FlushFileSystem();
    }

    private static void ValidateTree(SecureDirectory directory)
    {
        foreach (var (name, isDirectory) in directory.Entries())
        {
            if (isDirectory)
            {
                using var child = directory.OpenDirectory(name);
                ValidateTree(child);
            }
            else
            {
                using var file = directory.OpenRead(name);
            }
        }
    }

    /// <summary>Lists the files that <see cref="ComputeSourceIdentity"/> reads: all, except what a build writes and what belongs to other tools.</summary>
    /// <param name="sourceRoot">The folder of the sources.</param>
    /// <returns>The files, sorted by their relative path, which has <c>/</c> between the names.</returns>
    /// <exception cref="IOException">The folder does not exist or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The sources contain a link.</exception>
    internal static List<(string RelativePath, string FullPath)> ListSourceFiles(string sourceRoot)
    {
        sourceRoot = Path.GetFullPath(sourceRoot);
        if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException($"Source directory does not exist: '{sourceRoot}'.");
        var files = new List<(string RelativePath, string FullPath)>();
        using (var directory = new SecureDirectory(sourceRoot)) CollectSourceFiles(sourceRoot, directory, files);
        files.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return files;
    }

    private static void CollectSourceFiles(string rootDir, SecureDirectory currentDir, List<(string RelativePath, string FullPath)> files)
    {
        foreach (var (name, isDirectory) in currentDir.Entries())
        {
            if (isDirectory)
            {
                if (ExcludedSourceDirs.Contains(name)) continue;
                using var child = currentDir.OpenDirectory(name);
                CollectSourceFiles(rootDir, child, files);
            }
            else
            {
                string path = Path.Combine(currentDir.PathName, name);
                string rel = Path.GetRelativePath(rootDir, path).Replace('\\', '/');
                files.Add((rel, path));
            }
        }
    }

    private static void RejectSymlink(FileSystemInfo info, string path)
    {
        if (info.LinkTarget is not null ||
            (info.Attributes != (FileAttributes)(-1) && info.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new UnauthorizedAccessException($"Symlink or reparse point rejected at '{path}'.");
        }
    }

    private static void AppendTaggedString(IncrementalHash hash, string tag, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(tag));
        hash.AppendData([(byte)0]);
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([(byte)'\n']);
    }

    private static void AppendFileContents(IncrementalHash hash, string filePath)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16384);
        try
        {
            using var fs = SecureDirectory.OpenReadPath(filePath);
            long length = fs.Length;
            hash.AppendData(Encoding.UTF8.GetBytes(length.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            hash.AppendData([(byte)':']);
            long remaining = length;
            while (remaining > 0)
            {
                int read = fs.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (read == 0) throw new IOException("Source file changed size during identity computation.");
                hash.AppendData(buffer.AsSpan(0, read));
                remaining -= read;
            }
            if (fs.ReadByte() != -1) throw new IOException("Source file changed size during identity computation.");

            hash.AppendData([(byte)'\n']);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
