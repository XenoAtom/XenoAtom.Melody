// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Durable atomic boot state persisted in <c>boot-record.json</c> inside the supervisor-owned
/// generations directory (<c>/melody/bin</c>). Replaces non-atomic dual-symlink activation.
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

    /// <summary>Gets or sets the number of launch attempts made for <see cref="PendingGenerationId"/>.</summary>
    public int PendingAttempts { get; set; }

    /// <summary>Gets or sets the number of consecutive launch failures of <see cref="ConfirmedGenerationId"/>.</summary>
    public int ConfirmedFailures { get; set; }

    /// <summary>Gets or sets the maximum launch attempts permitted before triggering rollback.</summary>
    public int MaxAttempts { get; set; } = BootConfig.DefaultMaxAttempts;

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
/// hashing, staged output validation + <c>fsync</c> installation, atomic <c>boot-record.json</c> persistence,
/// and bounded automatic rollback decisions.
/// </summary>
public sealed class GenerationStore
{
    /// <summary>Filename of the single atomic boot record JSON file.</summary>
    public const string BootRecordFileName = "boot-record.json";

    /// <summary>Directory prefix for immutable generation directories.</summary>
    public const string GenerationPrefix = "gen-";

    private static readonly HashSet<string> ExcludedSourceDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        ".idea",
        "TestResults",
    };

    private readonly string _rootDirectory;
    private readonly int _defaultMaxAttempts;

    /// <summary>
    /// Initializes a new <see cref="GenerationStore"/> rooted at <paramref name="rootDirectory"/> (normally <c>/melody/bin</c>).
    /// </summary>
    /// <param name="rootDirectory">Supervisor-owned directory containing <c>boot-record.json</c> and <c>gen-*</c> directories.</param>
    /// <param name="defaultMaxAttempts">Default maximum launch attempts before rollback (clamped to 1..10).</param>
    public GenerationStore(string rootDirectory, int defaultMaxAttempts = BootConfig.DefaultMaxAttempts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        _rootDirectory = Path.GetFullPath(rootDirectory);
        _defaultMaxAttempts = Math.Clamp(defaultMaxAttempts, 1, 10);
    }

    /// <summary>Gets the supervisor-owned root directory path.</summary>
    public string RootDirectory => _rootDirectory;

    /// <summary>Gets the folder with the shared frameworks that a generation manifest is verified against.</summary>
    internal string SharedFrameworksRoot { get; init; } = MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot;

    /// <summary>Gets the full path to <c>boot-record.json</c>.</summary>
    public string BootRecordPath => Path.Combine(_rootDirectory, BootRecordFileName);

    /// <summary>Gets the full directory path for <paramref name="generationId"/>.</summary>
    /// <param name="generationId">Validated generation identifier.</param>
    /// <returns>The full path <c>&lt;RootDirectory&gt;/gen-&lt;generationId&gt;</c>.</returns>
    public string GetGenerationDirectory(string generationId)
    {
        ValidateGenerationId(generationId);
        return Path.Combine(_rootDirectory, GenerationPrefix + generationId);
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

        string sourceRoot = Path.GetFullPath(inputs.SourceRoot);
        using var sourceDirectory = new SecureDirectory(sourceRoot);
        if (!Directory.Exists(sourceRoot))
        {
            throw new DirectoryNotFoundException($"Source directory does not exist: '{sourceRoot}'.");
        }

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

        var files = new List<(string RelativePath, string FullPath)>();
        CollectSourceFiles(sourceRoot, sourceDirectory, files);
        files.Sort(static (a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));

        foreach ((string relPath, string fullPath) in files)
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
    /// Loads <c>boot-record.json</c>. If the file does not exist or is corrupted/unreadable,
    /// returns a clean default <see cref="BootRecord"/> (with <paramref name="wasCorrupted"/> set when corruption occurred)
    /// so PID 1 never panics on storage corruption.
    /// </summary>
    public BootRecord LoadBootRecord(out bool wasCorrupted)
    {
        wasCorrupted = false;
        if (!File.Exists(BootRecordPath))
        {
            return new BootRecord { MaxAttempts = _defaultMaxAttempts };
        }

        try
        {
            using var file = SecureDirectory.OpenReadPath(BootRecordPath);
            if (file.Length > 64 * 1024) throw new InvalidDataException("Boot record exceeds its size limit.");
            using var reader = new StreamReader(file, Encoding.UTF8);
            string json = reader.ReadToEnd();
            BootRecord? record = JsonSerializer.Deserialize(json, MelodyJsonContext.Default.BootRecord);
            if (record is null || record.SchemaVersion != 1)
            {
                wasCorrupted = true;
                return new BootRecord
                {
                    MaxAttempts = _defaultMaxAttempts,
                    LastFailureReason = "boot-record.json failed schema validation.",
                };
            }

            if ((record.ConfirmedGenerationId is not null && !IsValidGenerationId(record.ConfirmedGenerationId)) ||
                (record.PendingGenerationId is not null && !IsValidGenerationId(record.PendingGenerationId)) ||
                (record.PreviousGenerationId is not null && !IsValidGenerationId(record.PreviousGenerationId)))
            {
                wasCorrupted = true;
                return new BootRecord
                {
                    MaxAttempts = _defaultMaxAttempts,
                    LastFailureReason = "boot-record.json contained invalid generation identifiers.",
                };
            }

            record.MaxAttempts = Math.Clamp(record.MaxAttempts <= 0 ? _defaultMaxAttempts : record.MaxAttempts, 1, 10);
            if (record.PendingAttempts < 0)
            {
                record.PendingAttempts = 0;
            }

            if (record.ConfirmedFailures < 0)
            {
                record.ConfirmedFailures = 0;
            }

            return record;
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or LinuxException)
        {
            wasCorrupted = true;
            return new BootRecord
            {
                MaxAttempts = _defaultMaxAttempts,
                LastFailureReason = $"Corrupted boot-record.json: {ex.Message}",
            };
        }
    }

    /// <summary>
    /// Atomically persists <paramref name="record"/> to <c>boot-record.json</c> via write-temp + fsync + atomic rename + directory fsync.
    /// </summary>
    /// <param name="record">The boot record to persist.</param>
    public void SaveBootRecordAtomic(BootRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        using var root = OpenOrCreateRoot();

        record.SchemaVersion = 1;
        record.MaxAttempts = Math.Clamp(record.MaxAttempts <= 0 ? _defaultMaxAttempts : record.MaxAttempts, 1, 10);
        record.UpdatedAtUtc = DateTimeOffset.UtcNow;

        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(record, MelodyIndentedJsonContext.Default.BootRecord);
        string tempPath = Path.Combine(root.AccessPath, $".{BootRecordFileName}.tmp.{Guid.NewGuid():N}");

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(utf8);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, Path.Combine(root.AccessPath, BootRecordFileName), overwrite: true);
            root.Flush();
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    /// <summary>
    /// Records <paramref name="generationId"/> as the pending generation with reset attempt counter and persists atomically.
    /// </summary>
    public BootRecord RecordPendingGeneration(string generationId)
    {
        ValidateGenerationId(generationId);
        BootRecord record = LoadBootRecord(out _);
        record.PendingGenerationId = generationId;
        record.PendingAttempts = 0;
        record.LastFailureReason = null;
        SaveBootRecordAtomic(record);
        return record;
    }

    /// <summary>
    /// Selects the next immutable generation to launch according to the durable boot record,
    /// incrementing attempt counters and performing automatic rollback when retries are exhausted.
    /// </summary>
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
            if (validPending && record.PendingAttempts < record.MaxAttempts)
            {
                record.PendingAttempts++;
                SaveBootRecordAtomic(record);
                return new GenerationLaunchDecision(
                    record.PendingGenerationId,
                    GetGenerationDirectory(record.PendingGenerationId),
                    IsPending: true,
                    IsRollback: false,
                    EnterRecovery: false,
                    Reason: $"Launching pending generation '{record.PendingGenerationId}' (attempt {record.PendingAttempts}/{record.MaxAttempts}).");
            }

            // Pending generation exhausted retries or is missing -> roll back.
            string failedPending = record.PendingGenerationId;
            record.PendingGenerationId = null;
            record.PendingAttempts = 0;
            record.LastFailureReason = validPending
                ? $"Pending generation '{failedPending}' exceeded max attempts ({record.MaxAttempts}); rolling back."
                : $"Pending generation '{failedPending}' directory is missing or invalid; rolling back.";
            dirty = true;
            rolledBack = true;
        }

        // 2. Try ConfirmedGenerationId if present, valid, and not exhausted by repeated crashes.
        if (!string.IsNullOrEmpty(record.ConfirmedGenerationId) &&
            record.ConfirmedFailures < record.MaxAttempts &&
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

        // 3. Try PreviousGenerationId if confirmed generation is missing or repeatedly crashed.
        if (!string.IsNullOrEmpty(record.PreviousGenerationId) &&
            !string.Equals(record.PreviousGenerationId, record.ConfirmedGenerationId, StringComparison.Ordinal) &&
            IsGenerationDirectoryValid(record.PreviousGenerationId, requiredRelativeFiles))
        {
            string previous = record.PreviousGenerationId;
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
    /// Durably confirms <paramref name="generationId"/> after it passes Stage 2 readiness and grace checks.
    /// Promotes a pending generation to confirmed and retains the prior confirmed generation as <see cref="BootRecord.PreviousGenerationId"/>.
    /// </summary>
    public BootRecord ConfirmActiveGeneration(string generationId)
    {
        ValidateGenerationId(generationId);
        BootRecord record = LoadBootRecord(out _);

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
            // a generation that repeatedly signals ready then crashes retry forever.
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
            record.ConfirmedFailures = Math.Min(record.MaxAttempts, (int)Math.Min(int.MaxValue, (long)record.ConfirmedFailures + 1));
        }

        SaveBootRecordAtomic(record);
        return record;
    }

    /// <summary>
    /// Explicitly requests a rollback to <see cref="BootRecord.PreviousGenerationId"/> (for example from the recovery console).
    /// </summary>
    /// <returns><see langword="true"/> if a rollback target existed and was promoted; otherwise <see langword="false"/>.</returns>
    public bool TryForceRollback(IReadOnlyList<string>? requiredRelativeFiles = null)
    {
        BootRecord record = LoadBootRecord(out _);
        if (!string.IsNullOrEmpty(record.PendingGenerationId))
        {
            record.PendingGenerationId = null;
            record.PendingAttempts = 0;
            record.LastFailureReason = "Manual rollback requested.";
            SaveBootRecordAtomic(record);
            return IsGenerationDirectoryValid(record.ConfirmedGenerationId, requiredRelativeFiles) ||
                   IsGenerationDirectoryValid(record.PreviousGenerationId, requiredRelativeFiles);
        }

        if (!string.IsNullOrEmpty(record.PreviousGenerationId) &&
            IsGenerationDirectoryValid(record.PreviousGenerationId, requiredRelativeFiles))
        {
            record.ConfirmedGenerationId = record.PreviousGenerationId;
            record.PreviousGenerationId = null;
            record.ConfirmedFailures = 0;
            record.LastFailureReason = "Manual rollback to previous generation.";
            SaveBootRecordAtomic(record);
            return true;
        }

        return false;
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

    private static void FlushDirectoryTree(string directory)
    {
        using var root = new SecureDirectory(directory);
        ValidateTree(root, flush: true);
    }

    private static void ValidateTree(SecureDirectory directory, bool flush = false)
    {
        foreach (var (name, isDirectory) in directory.Entries())
        {
            if (isDirectory)
            {
                using var child = directory.OpenDirectory(name);
                ValidateTree(child, flush);
            }
            else
            {
                using var file = directory.OpenRead(name);
                if (flush && OperatingSystem.IsLinux())
                    LinuxFs.Fsync(BorrowedFd.FromRaw((int)file.SafeFileHandle.DangerousGetHandle())).ThrowIfError("fsync generation file");
            }
        }
        if (flush) directory.Flush();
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
