// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Wire request envelope received over the Melody <c>virtio-serial</c> dev channel.
/// Matches <c>XenoAtom.Qmp.McpServer.MelodyGuestChannelClient</c> byte-for-byte.
/// </summary>
internal sealed record GuestChannelRequestEnvelope(int Version, string Id, string Op, JsonElement? Payload);

/// <summary>
/// Wire response envelope sent over the Melody <c>virtio-serial</c> dev channel.
/// Matches <c>XenoAtom.Qmp.McpServer.MelodyGuestChannelClient</c> byte-for-byte.
/// </summary>
internal sealed record GuestChannelResponseEnvelope(int Version, string Id, bool Ok, string? Error, JsonElement? Payload);

/// <summary>
/// Request payload for <c>guest_inspect</c>.
/// </summary>
internal sealed record GuestInspectRequestPayload(bool IncludeUiTree);

/// <summary>
/// Display telemetry reported by the Melody guest over <c>guest_inspect</c>.
/// </summary>
/// <param name="Width">Active framebuffer width in pixels.</param>
/// <param name="Height">Active framebuffer height in pixels.</param>
/// <param name="Backend">Active display/renderer backend name.</param>
public sealed record GuestDisplayInfo(int Width, int Height, string? Backend);

/// <summary>
/// Service status entry reported by the Melody guest over <c>guest_inspect</c>.
/// </summary>
/// <param name="Name">Service identifier.</param>
/// <param name="State">Current service state.</param>
/// <param name="Pid">Optional guest process ID.</param>
public sealed record GuestServiceInfo(string Name, string State, int? Pid);

/// <summary>
/// Telemetry snapshot returned by <c>guest_inspect</c>.
/// </summary>
/// <param name="ProtocolVersion">Guest telemetry schema version (currently 1).</param>
/// <param name="Generation">Active Melody OS generation identifier.</param>
/// <param name="Display">Optional display subsystem info.</param>
/// <param name="Services">Running or supervised guest services.</param>
/// <param name="UiTree">Optional structured UI tree snapshot.</param>
public sealed record GuestInspectResult(
    int ProtocolVersion,
    string? Generation,
    GuestDisplayInfo? Display,
    IReadOnlyList<GuestServiceInfo>? Services,
    JsonElement? UiTree);

/// <summary>
/// Request payload for <c>guest_logs</c>.
/// </summary>
internal sealed record GuestLogsRequestPayload(int Boot = 0, bool WarningsOnly = false, int Count = 100);

/// <summary>
/// Result returned by <c>guest_logs</c>.
/// </summary>
/// <param name="Text">A line about the boot, then its messages in the order of their time.</param>
public sealed record GuestLogsResult(string Text);

/// <summary>
/// Single staged file entry transferred over the dev channel during <c>guest_sync</c>.
/// </summary>
internal sealed record GuestSyncFileEntry(string RelativePath, string Sha256, long SizeBytes, string ContentBase64);

/// <summary>
/// Request payload for <c>guest_sync</c>.
/// </summary>
internal sealed record GuestSyncRequestPayload(string ManifestSha256, IReadOnlyList<GuestSyncFileEntry> Files);

/// <summary>
/// Per-file SHA-256 verification acknowledgment returned by the Melody guest during <c>guest_sync</c>.
/// </summary>
/// <param name="RelativePath">The normalized relative path.</param>
/// <param name="Sha256">The verified lowercase SHA-256 hex digest.</param>
/// <param name="SizeBytes">The byte size written into the guest source tree.</param>
public sealed record GuestSyncFileAck(string RelativePath, string Sha256, long SizeBytes);

/// <summary>
/// Result returned by <c>guest_sync</c>.
/// </summary>
/// <param name="Committed">Whether the guest atomically committed the staged tree.</param>
/// <param name="ManifestSha256">Manifest SHA-256 acknowledged by the guest.</param>
/// <param name="FileCount">Number of files synchronized.</param>
/// <param name="TotalBytes">Total raw bytes synchronized.</param>
/// <param name="Files">Per-file verification acknowledgments.</param>
public sealed record GuestSyncResult(
    bool Committed,
    string ManifestSha256,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<GuestSyncFileAck> Files);

/// <summary>
/// Request payload for <c>guest_rebuild</c>.
/// </summary>
internal sealed record GuestRebuildRequestPayload(string? Target, bool RestartAfterBuild = true);

/// <summary>
/// Result returned by <c>guest_rebuild</c>.
/// </summary>
/// <param name="Succeeded">Whether the guest incremental build succeeded.</param>
/// <param name="Generation">New Melody generation identifier, if built/activated.</param>
/// <param name="DurationMs">Guest build duration in milliseconds.</param>
/// <param name="Output">Bounded build diagnostics or output summary.</param>
public sealed record GuestRebuildResult(
    bool Succeeded,
    string? Generation,
    long DurationMs,
    string? Output);

/// <summary>
/// Request payload for <c>update</c>.
/// </summary>
internal sealed record GuestUpdateRequestPayload(string? Disk, string? ExtraArguments = null);

/// <summary>
/// Result returned by <c>update</c>.
/// </summary>
/// <param name="Succeeded">Whether the other copy of the system was written and starts next.</param>
/// <param name="Message">What happened, for people.</param>
public sealed record GuestUpdateResult(bool Succeeded, string Message);

/// <summary>
/// Configuration options for <see cref="GuestDevChannelHost"/>.
/// </summary>
public sealed class GuestDevChannelHostOptions
{
    /// <summary>Default Linux virtio-serial port path inside the Melody guest.</summary>
    public const string DefaultVirtioPortPath = "/dev/virtio-ports/org.xenoatom.melody.dev";

    /// <summary>Default maximum frame payload size (16 MiB, matching <c>MelodyGuestChannelClient</c>).</summary>
    public const int DefaultMaxFrameBytes = 16 * 1024 * 1024;

    /// <summary>Default maximum aggregate raw bytes accepted in a single <c>guest_sync</c> (16 MiB).</summary>
    public const int DefaultMaxSyncTotalBytes = 16 * 1024 * 1024;

    /// <summary>Maximum number of files permitted in a single <c>guest_sync</c> request.</summary>
    public const int MaxSyncFiles = 4096;

    /// <summary>
    /// Gets or sets whether admin-equivalent dev operations (<c>guest_sync</c>, <c>guest_rebuild</c> and <c>update</c>)
    /// are enabled. Defaults to <see langword="false"/> and must only be enabled when <c>melody.dev_channel=1</c>.
    /// </summary>
    public bool DevChannelEnabled { get; set; }

    /// <summary>Gets or sets the target guest source root directory for <c>guest_sync</c> (defaults to <c>/melody/src</c>).</summary>
    public string SourceRootDirectory { get; set; } = "/melody/src";

    /// <summary>Gets or sets the Linux virtio-serial device path.</summary>
    public string VirtioPortPath { get; set; } = DefaultVirtioPortPath;

    /// <summary>Gets or sets the maximum accepted wire frame byte size.</summary>
    public int MaxFrameBytes { get; set; } = DefaultMaxFrameBytes;

    /// <summary>Gets or sets the maximum total raw file bytes accepted per <c>guest_sync</c>.</summary>
    public int MaxSyncTotalBytes { get; set; } = DefaultMaxSyncTotalBytes;

    /// <summary>Gets or sets the callback serving read-only <c>guest_inspect</c> snapshots.</summary>
    public required Func<bool, CancellationToken, Task<GuestInspectResult>> InspectHandler { get; init; }

    /// <summary>
    /// Gets or sets the optional callback serving read-only <c>guest_logs</c> requests: the boot (0 for this one, -1 for the one before),
    /// whether to leave out the messages below a warning, and the maximum number of messages.
    /// </summary>
    public Func<int, bool, int, CancellationToken, Task<GuestLogsResult>>? LogsHandler { get; init; }

    /// <summary>Gets or sets the optional callback serving <c>guest_rebuild</c> when <see cref="DevChannelEnabled"/> is <see langword="true"/>.</summary>
    public Func<string?, bool, CancellationToken, Task<GuestRebuildResult>>? RebuildHandler { get; init; }

    /// <summary>
    /// Gets or sets the optional callback serving <c>update</c> when <see cref="DevChannelEnabled"/> is <see langword="true"/>: the disk
    /// with the new version of the system, and the kernel parameters to add to it.
    /// </summary>
    public Func<string, string?, CancellationToken, Task<GuestUpdateResult>>? UpdateHandler { get; init; }
}

/// <summary>
/// Guest-side framed server matching <c>XenoAtom.Qmp.McpServer.MelodyGuestChannelClient</c> byte-for-byte
/// over <c>/dev/virtio-ports/org.xenoatom.melody.dev</c> or an injected <see cref="Stream"/>.
/// Serves <c>inspect</c>, <c>logs</c>, <c>sync</c> (staged atomic writes with path/symlink escape rejection and SHA-256 verification),
/// <c>rebuild</c> and <c>update</c> (all three strictly gated on <see cref="GuestDevChannelHostOptions.DevChannelEnabled"/>).
/// </summary>
public sealed class GuestDevChannelHost
{
    /// <summary>Supported wire protocol version (1).</summary>
    public const int ProtocolVersion = 1;

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly GuestDevChannelHostOptions _options;
    private static readonly Logger Log = LogManager.GetLogger("dev-channel");
    private readonly SemaphoreSlim _requestLock = new(1, 1);

    /// <summary>
    /// Initializes a new <see cref="GuestDevChannelHost"/>.
    /// </summary>
    /// <param name="options">Host options and handlers.</param>
    public GuestDevChannelHost(GuestDevChannelHostOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.InspectHandler);
        if (options.MaxFrameBytes < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFrameBytes must be at least 4096.");
        }

        if (options.MaxSyncTotalBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSyncTotalBytes must be positive.");
        }

        _options = new GuestDevChannelHostOptions
        {
            DevChannelEnabled = options.DevChannelEnabled,
            SourceRootDirectory = options.SourceRootDirectory,
            VirtioPortPath = options.VirtioPortPath,
            MaxFrameBytes = options.MaxFrameBytes,
            MaxSyncTotalBytes = options.MaxSyncTotalBytes,
            InspectHandler = options.InspectHandler,
            LogsHandler = options.LogsHandler,
            RebuildHandler = options.RebuildHandler,
            UpdateHandler = options.UpdateHandler,
        };
    }

    /// <summary>
    /// Opens <see cref="GuestDevChannelHostOptions.VirtioPortPath"/> and serves framed requests until
    /// EOF or <paramref name="cancellationToken"/> is triggered.
    /// </summary>
    public async Task RunOnDeviceAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            _options.VirtioPortPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);
        await ServeStreamAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves framed dev-channel requests over <paramref name="stream"/> until EOF, fatal framing error,
    /// or <paramref name="cancellationToken"/> cancellation.
    /// </summary>
    public async Task ServeStreamAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] lengthPrefix = new byte[4];

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!await TryReadExactlyAsync(stream, lengthPrefix, cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            uint frameLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthPrefix);
            if (frameLength == 0 || frameLength > (uint)_options.MaxFrameBytes)
            {
                Log.Warn($"Closing stream due to invalid frame length {frameLength}.");
                throw new InvalidDataException($"Invalid guest channel frame length {frameLength} (allowed 1..{_options.MaxFrameBytes}).");
            }

            byte[] frameBytes = ArrayPool<byte>.Shared.Rent((int)frameLength);
            GuestChannelResponseEnvelope response;
            try
            {
                if (!await TryReadExactlyAsync(stream, frameBytes.AsMemory(0, (int)frameLength), cancellationToken).ConfigureAwait(false))
                {
                    throw new EndOfStreamException("Guest channel stream ended mid-frame.");
                }

                response = await HandleFrameAsync(frameBytes.AsMemory(0, (int)frameLength), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(frameBytes);
            }

            await WriteResponseAsync(stream, response, lengthPrefix, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<GuestChannelResponseEnvelope> HandleFrameAsync(ReadOnlyMemory<byte> frameBytes, CancellationToken cancellationToken)
    {
        GuestChannelRequestEnvelope? request;
        try
        {
            request = JsonSerializer.Deserialize(frameBytes.Span, GuestChannelJsonContext.Default.GuestChannelRequestEnvelope);
        }
        catch (JsonException ex)
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, string.Empty, false, $"Malformed JSON request: {ex.Message}", null);
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Id) || string.IsNullOrWhiteSpace(request.Op))
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request?.Id ?? string.Empty, false, "Request envelope is missing required fields.", null);
        }

        if (request.Version != ProtocolVersion)
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, $"Unsupported guest channel protocol version {request.Version}.", null);
        }
        if (request.Id.Length > 256)
            throw new InvalidDataException("Request IDs must not exceed 256 characters.");
        if (request.Payload is { } invalid && invalid.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, "Request payload must be an object.", null);

        try
        {
            await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return request.Op switch
                {
                    "inspect" => await HandleInspectAsync(request, cancellationToken).ConfigureAwait(false),
                    "logs" => await HandleLogsAsync(request, cancellationToken).ConfigureAwait(false),
                    "sync" => HandleSync(request, cancellationToken),
                    "rebuild" => await HandleRebuildAsync(request, cancellationToken).ConfigureAwait(false),
                    "update" => await HandleUpdateAsync(request, cancellationToken).ConfigureAwait(false),
                    _ => new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, $"Unknown guest channel operation '{request.Op}'.", null),
                };
            }
            finally { _requestLock.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Operation '{request.Op}' failed: {ex.Message}");
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, ex.Message, null);
        }
    }

    private async Task<GuestChannelResponseEnvelope> HandleInspectAsync(
        GuestChannelRequestEnvelope request,
        CancellationToken cancellationToken)
    {
        bool includeUiTree = false;
        if (request.Payload is { ValueKind: JsonValueKind.Object } payloadElement)
        {
            GuestInspectRequestPayload? payload = payloadElement.Deserialize(GuestChannelJsonContext.Default.GuestInspectRequestPayload);
            includeUiTree = payload?.IncludeUiTree ?? false;
        }

        GuestInspectResult result = await _options.InspectHandler(includeUiTree, cancellationToken).ConfigureAwait(false);
        JsonElement resultElement = JsonSerializer.SerializeToElement(result, GuestChannelJsonContext.Default.GuestInspectResult);
        return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, true, null, resultElement);
    }

    private async Task<GuestChannelResponseEnvelope> HandleLogsAsync(
        GuestChannelRequestEnvelope request,
        CancellationToken cancellationToken)
    {
        if (_options.LogsHandler is null)
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, "The guest has no log to read.", null);
        }

        GuestLogsRequestPayload? payload = request.Payload is { ValueKind: JsonValueKind.Object } payloadElement
            ? payloadElement.Deserialize(GuestChannelJsonContext.Default.GuestLogsRequestPayload)
            : null;
        payload ??= new GuestLogsRequestPayload();

        GuestLogsResult result = await _options.LogsHandler(payload.Boot, payload.WarningsOnly, payload.Count, cancellationToken).ConfigureAwait(false);
        JsonElement resultElement = JsonSerializer.SerializeToElement(result, GuestChannelJsonContext.Default.GuestLogsResult);
        return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, true, null, resultElement);
    }

    private GuestChannelResponseEnvelope HandleSync(
        GuestChannelRequestEnvelope request,
        CancellationToken cancellationToken)
    {
        if (!_options.DevChannelEnabled)
        {
            return new GuestChannelResponseEnvelope(
                ProtocolVersion,
                request.Id,
                false,
                "Dev channel 'sync' is disabled (melody.dev_channel=1 required).",
                null);
        }

        if (request.Payload is not { ValueKind: JsonValueKind.Object } payloadElement)
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, "Missing 'sync' request payload.", null);
        }

        GuestSyncRequestPayload? payload = payloadElement.Deserialize(GuestChannelJsonContext.Default.GuestSyncRequestPayload);
        if (payload is null || payload.Files is null || payload.Files.Count is < 1 or > GuestDevChannelHostOptions.MaxSyncFiles)
        {
            return new GuestChannelResponseEnvelope(
                ProtocolVersion,
                request.Id,
                false,
                $"guest_sync requires between 1 and {GuestDevChannelHostOptions.MaxSyncFiles} files.",
                null);
        }

        if (string.IsNullOrWhiteSpace(payload.ManifestSha256))
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, "Missing manifestSha256.", null);
        }

        string sourceRoot = Path.GetFullPath(_options.SourceRootDirectory);
        ValidateDirectoryAncestorsNoSymlinks(sourceRoot);
        // The source root is provisioned by boot, never created through request-controlled paths.
        if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException(sourceRoot);

        var seenPaths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var verifiedEntries = new List<(string NormalizedRelPath, string Sha256, byte[] Content)>(payload.Files.Count);
        long cumulativeBytes = 0;

        foreach (GuestSyncFileEntry entry in payload.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry is null)
            {
                throw new InvalidDataException("Null file entry in guest_sync request.");
            }

            string normalizedRel = ValidateAndNormalizeRelativePath(entry.RelativePath);
            if (!seenPaths.Add(normalizedRel))
            {
                throw new InvalidDataException($"Duplicate relativePath '{normalizedRel}' in guest_sync request.");
            }

            if (entry.SizeBytes < 0 || entry.SizeBytes > _options.MaxSyncTotalBytes - cumulativeBytes)
            {
                throw new InvalidDataException($"Sync payload exceeds maximum allowed size ({_options.MaxSyncTotalBytes} bytes) at '{normalizedRel}'.");
            }

            if (entry.ContentBase64 is null)
            {
                throw new InvalidDataException($"Missing contentBase64 for '{normalizedRel}'.");
            }

            byte[] content;
            try
            {
                content = Convert.FromBase64String(entry.ContentBase64);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"Invalid base64 content for '{normalizedRel}': {ex.Message}", ex);
            }

            if (content.LongLength != entry.SizeBytes)
            {
                throw new InvalidDataException($"Decoded byte length ({content.LongLength}) does not match declared sizeBytes ({entry.SizeBytes}) for '{normalizedRel}'.");
            }

            cumulativeBytes += content.LongLength;
            if (cumulativeBytes > _options.MaxSyncTotalBytes)
            {
                throw new InvalidDataException($"Sync payload exceeded maximum allowed total size ({_options.MaxSyncTotalBytes} bytes).");
            }

            string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(content));
            if (string.IsNullOrWhiteSpace(entry.Sha256) || !string.Equals(actualSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 mismatch for '{normalizedRel}': expected '{entry.Sha256}', computed '{actualSha256}'.");
            }

            // Ensure target path inside sourceRoot stays strictly inside sourceRoot and crosses no symlinks.
            ValidateTargetSubtreeNoSymlinks(sourceRoot, normalizedRel);
            verifiedEntries.Add((normalizedRel, actualSha256, content));
        }

        // Verify manifest SHA-256 matches MelodyGuestChannelClient.ComputeManifestSha256 byte-for-byte.
        string expectedManifestSha256 = ComputeManifestSha256(verifiedEntries);
        if (!string.Equals(expectedManifestSha256, payload.ManifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Manifest SHA-256 mismatch: expected '{payload.ManifestSha256}', computed '{expectedManifestSha256}'.");
        }

        var acks = new List<GuestSyncFileAck>(verifiedEntries.Count);
        foreach (var entry in verifiedEntries)
        {
            acks.Add(new GuestSyncFileAck(entry.NormalizedRelPath, entry.Sha256, entry.Content.LongLength));
        }
        using (var transaction = new SourceTreeTransaction(sourceRoot))
        {
            foreach (var entry in verifiedEntries)
            {
                string destination = Path.Combine(transaction.Folder, entry.NormalizedRelPath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.WriteAllBytes(destination, entry.Content);
            }
            transaction.Commit();
        }

        var result = new GuestSyncResult(
            Committed: true,
            ManifestSha256: expectedManifestSha256,
            FileCount: acks.Count,
            TotalBytes: cumulativeBytes,
            Files: acks);

        JsonElement resultElement = JsonSerializer.SerializeToElement(result, GuestChannelJsonContext.Default.GuestSyncResult);
        return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, true, null, resultElement);
    }

    private async Task<GuestChannelResponseEnvelope> HandleRebuildAsync(
        GuestChannelRequestEnvelope request,
        CancellationToken cancellationToken)
    {
        if (!_options.DevChannelEnabled)
        {
            return new GuestChannelResponseEnvelope(
                ProtocolVersion,
                request.Id,
                false,
                "Dev channel 'rebuild' is disabled (melody.dev_channel=1 required).",
                null);
        }

        if (_options.RebuildHandler is null)
        {
            return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, "Guest rebuild handler is not configured.", null);
        }

        string? target = null;
        bool restartAfterBuild = true;
        if (request.Payload is { ValueKind: JsonValueKind.Object } payloadElement)
        {
            GuestRebuildRequestPayload? payload = payloadElement.Deserialize(GuestChannelJsonContext.Default.GuestRebuildRequestPayload);
            if (payload is not null)
            {
                target = payload.Target;
                restartAfterBuild = payload.RestartAfterBuild;
            }
        }

        GuestRebuildResult result = await _options.RebuildHandler(target, restartAfterBuild, cancellationToken).ConfigureAwait(false);
        JsonElement resultElement = JsonSerializer.SerializeToElement(result, GuestChannelJsonContext.Default.GuestRebuildResult);
        return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, true, null, resultElement);
    }

    private async Task<GuestChannelResponseEnvelope> HandleUpdateAsync(GuestChannelRequestEnvelope request, CancellationToken cancellationToken)
    {
        string? error = null;
        if (!_options.DevChannelEnabled) error = "Dev channel 'update' is disabled (melody.dev_channel=1 required).";
        else if (_options.UpdateHandler is null) error = "Guest update handler is not configured.";
        GuestUpdateRequestPayload? payload = error is null && request.Payload is { ValueKind: JsonValueKind.Object } payloadElement
            ? payloadElement.Deserialize(GuestChannelJsonContext.Default.GuestUpdateRequestPayload)
            : null;
        if (error is null && string.IsNullOrWhiteSpace(payload?.Disk)) error = "Dev channel 'update' needs a disk.";
        if (error is not null) return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, false, error, null);

        GuestUpdateResult result = await _options.UpdateHandler!(payload!.Disk!, payload.ExtraArguments, cancellationToken).ConfigureAwait(false);
        JsonElement resultElement = JsonSerializer.SerializeToElement(result, GuestChannelJsonContext.Default.GuestUpdateResult);
        return new GuestChannelResponseEnvelope(ProtocolVersion, request.Id, true, null, resultElement);
    }

    private async Task WriteResponseAsync(Stream stream, GuestChannelResponseEnvelope response, byte[] prefix, CancellationToken cancellationToken)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(response, GuestChannelJsonContext.Default.GuestChannelResponseEnvelope);
        if (body.Length > _options.MaxFrameBytes)
        {
            var truncatedError = new GuestChannelResponseEnvelope(
                ProtocolVersion,
                response.Id,
                false,
                $"Response payload exceeded maximum frame size ({_options.MaxFrameBytes} bytes).",
                null);
            body = JsonSerializer.SerializeToUtf8Bytes(truncatedError, GuestChannelJsonContext.Default.GuestChannelResponseEnvelope);
            if (body.Length > _options.MaxFrameBytes)
                throw new InvalidDataException("Response ID cannot fit in a bounded error frame.");
        }

        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)body.Length);
        await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> TryReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.Slice(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return offset == 0 ? false : throw new EndOfStreamException("Unexpected EOF in guest channel frame.");
            }

            offset += read;
        }

        return true;
    }

    /// <summary>
    /// Computes the exact deterministic manifest SHA-256 matching <c>MelodyGuestChannelClient.ComputeManifestSha256</c>.
    /// </summary>
    internal static string ComputeManifestSha256(IReadOnlyList<(string NormalizedRelPath, string Sha256, byte[] Content)> entries)
    {
        var sb = new StringBuilder();
        foreach (var entry in entries.OrderBy(static e => e.NormalizedRelPath, StringComparer.Ordinal))
        {
            sb.Append(entry.NormalizedRelPath)
                .Append(':')
                .Append(entry.Sha256)
                .Append(':')
                .Append(entry.Content.LongLength.ToString(CultureInfo.InvariantCulture))
                .Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Strictly validates a portable relative file path, rejecting rooted paths, traversal (<c>..</c>),
    /// empty/<c>.</c> segments, NUL/control chars, reserved device names, and drive-letter prefixes.
    /// </summary>
    public static string ValidateAndNormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new UnauthorizedAccessException("Relative path must not be empty.");
        }

        if (relativePath.Contains('\0'))
        {
            throw new UnauthorizedAccessException("Relative path must not contain NUL characters.");
        }

        if (Path.IsPathRooted(relativePath) ||
            relativePath.StartsWith('/') ||
            relativePath.StartsWith('\\') ||
            (relativePath.Length >= 2 && relativePath[1] == ':'))
        {
            throw new UnauthorizedAccessException($"Path '{relativePath}' must be relative to the source root.");
        }

        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        var clean = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg == ".")
            {
                throw new UnauthorizedAccessException($"Path '{relativePath}' contains empty or current-directory segments.");
            }

            if (seg == "..")
            {
                throw new UnauthorizedAccessException($"Path traversal segment '..' is not allowed in '{relativePath}'.");
            }

            if (seg.StartsWith(".melody-sync-stage-", StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException($"Reserved internal staging segment '{seg}' is not allowed.");
            }

            ValidateSegmentName(seg);
            clean.Add(seg);
        }

        return string.Join('/', clean);
    }

    private static void ValidateSegmentName(string name)
    {
        if (name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(static c => c < ' ' || c is ':' or '<' or '>' or '"' or '|' or '?' or '*'))
        {
            throw new UnauthorizedAccessException($"Invalid path segment '{name}'.");
        }

        string stem = name.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && stem[3] is >= '1' and <= '9' &&
             (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))))
        {
            throw new UnauthorizedAccessException($"Reserved device name '{name}' is not allowed.");
        }
    }

    private static void ValidateDirectoryAncestorsNoSymlinks(string fullPath)
    {
        for (DirectoryInfo? dir = new(Path.GetFullPath(fullPath)); dir is not null; dir = dir.Parent)
        {
            if (IsSymlinkOrReparsePoint(dir))
            {
                throw new UnauthorizedAccessException($"Source root ancestor '{dir.FullName}' must not be a symlink or reparse point.");
            }
        }
    }

    private static void ValidateTargetSubtreeNoSymlinks(string sourceRoot, string normalizedRelPath)
    {
        string canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRoot)) + Path.DirectorySeparatorChar;
        string[] segments = normalizedRelPath.Split('/');
        string candidateFull = Path.GetFullPath(Path.Combine([sourceRoot, .. segments]));
        if (!candidateFull.StartsWith(canonicalRoot, PathComparison))
        {
            throw new UnauthorizedAccessException($"Resolved target path for '{normalizedRelPath}' escapes source root.");
        }

        string current = Path.TrimEndingDirectorySeparator(canonicalRoot);
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileSystemInfo info = i == segments.Length - 1 ? new FileInfo(current) : new DirectoryInfo(current);
            if (IsSymlinkOrReparsePoint(info))
            {
                throw new UnauthorizedAccessException($"Symlink or reparse point detected in target path at '{segments[i]}'.");
            }

            if (i < segments.Length - 1 && File.Exists(current))
            {
                throw new UnauthorizedAccessException($"Intermediate path component '{segments[i]}' is a file, not a directory.");
            }
        }
    }

    private static bool IsSymlinkOrReparsePoint(FileSystemInfo info) =>
        info.LinkTarget is not null ||
        (info.Attributes != (FileAttributes)(-1) && info.Attributes.HasFlag(FileAttributes.ReparsePoint));

}
