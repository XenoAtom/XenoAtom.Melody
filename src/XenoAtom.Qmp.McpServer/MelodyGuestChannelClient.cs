// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Qmp.McpServer;

/// <summary>
/// Wire request envelope sent over the Melody <c>virtio-serial</c> dev channel.
/// </summary>
internal sealed record GuestChannelRequestEnvelope(int Version, string Id, string Op, JsonElement? Payload);

/// <summary>
/// Wire response envelope received from the Melody <c>virtio-serial</c> dev channel.
/// </summary>
internal sealed record GuestChannelResponseEnvelope(int Version, string Id, bool Ok, string? Error, JsonElement? Payload);

/// <summary>
/// Request payload for <c>guest_inspect</c>.
/// </summary>
internal sealed record GuestInspectRequestPayload(bool IncludeUiTree);

/// <summary>
/// Display telemetry reported by the Melody guest.
/// </summary>
/// <param name="Width">Active framebuffer width in pixels.</param>
/// <param name="Height">Active framebuffer height in pixels.</param>
/// <param name="Backend">Active display/renderer backend name.</param>
public sealed record GuestDisplayInfo(int Width, int Height, string? Backend);

/// <summary>
/// Service status entry reported by the Melody guest.
/// </summary>
/// <param name="Name">Service identifier.</param>
/// <param name="State">Current service state.</param>
/// <param name="Pid">Optional guest process ID.</param>
public sealed record GuestServiceInfo(string Name, string State, int? Pid);

/// <summary>
/// Telemetry snapshot returned by <c>guest_inspect</c>.
/// </summary>
/// <param name="ProtocolVersion">Guest telemetry schema version.</param>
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
internal sealed record GuestLogsRequestPayload(int Boot, bool WarningsOnly, int Count);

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
/// <param name="Sha256">The SHA-256 hex digest verified by the guest.</param>
/// <param name="SizeBytes">The byte size written into the guest staging tree.</param>
public sealed record GuestSyncFileAck(string RelativePath, string Sha256, long SizeBytes);

/// <summary>
/// Result returned by <c>guest_sync</c>.
/// </summary>
/// <param name="Committed">Whether the guest atomically committed the staged tree.</param>
/// <param name="ManifestSha256">Manifest SHA-256 acknowledged by the guest.</param>
/// <param name="FileCount">Number of files synchronized.</param>
/// <param name="TotalBytes">Total bytes transferred.</param>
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
internal sealed record GuestRebuildRequestPayload(string? Target, bool RestartAfterBuild);

/// <summary>
/// Result returned by <c>guest_rebuild</c>.
/// </summary>
/// <param name="Succeeded">Whether the guest incremental build succeeded.</param>
/// <param name="Generation">New Melody generation identifier, if activated.</param>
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
internal sealed record GuestUpdateRequestPayload(string Disk, string? ExtraArguments);

/// <summary>
/// Result returned by <c>update</c>.
/// </summary>
/// <param name="Succeeded">Whether the other copy of the system was written and starts next.</param>
/// <param name="Message">What happened, for people.</param>
public sealed record GuestUpdateResult(bool Succeeded, string Message);

/// <summary>
/// Framed length-prefixed JSON/binary client for the Melody <c>virtio-serial</c> guest telemetry and dev channel.
/// Each message is framed as a 4-byte little-endian unsigned byte length followed by a UTF-8 JSON envelope.
/// </summary>
public sealed class MelodyGuestChannelClient : IAsyncDisposable
{
    /// <summary>
    /// Current Melody guest channel wire protocol version.
    /// </summary>
    public const int ProtocolVersion = 1;

    /// <summary>
    /// Default maximum frame size (16 MiB).
    /// </summary>
    public const int DefaultMaxFrameBytes = 16 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly int _maxFrameBytes;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private long _nextRequestId;
    private volatile bool _isConnected;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="MelodyGuestChannelClient"/> class over an existing stream.
    /// </summary>
    /// <param name="stream">A readable and writable guest channel stream.</param>
    /// <param name="leaveOpen"><see langword="true"/> to leave <paramref name="stream"/> open on disposal.</param>
    /// <param name="maxFrameBytes">Maximum allowed wire frame payload size in bytes.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="maxFrameBytes"/> is less than 4096.</exception>
    public MelodyGuestChannelClient(Stream stream, bool leaveOpen = false, int maxFrameBytes = DefaultMaxFrameBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead || !stream.CanWrite)
        {
            throw new ArgumentException("Guest channel stream must be readable and writable.", nameof(stream));
        }

        if (maxFrameBytes < 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), maxFrameBytes, "maxFrameBytes must be at least 4096.");
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
        _maxFrameBytes = maxFrameBytes;
        _lifetimeToken = _lifetimeCts.Token;
        _isConnected = true;
    }

    /// <summary>
    /// Gets a value indicating whether the guest channel stream is currently connected.
    /// </summary>
    public bool IsConnected => _isConnected && Volatile.Read(ref _disposed) == 0;

    /// <summary>
    /// Connects a <see cref="MelodyGuestChannelClient"/> to a TCP or Unix domain socket endpoint.
    /// </summary>
    /// <param name="endPoint">The virtio-serial transport endpoint.</param>
    /// <param name="maxFrameBytes">Maximum allowed wire frame payload size in bytes.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A connected <see cref="MelodyGuestChannelClient"/>.</returns>
    public static async Task<MelodyGuestChannelClient> ConnectAsync(
        EndPoint endPoint,
        int maxFrameBytes = DefaultMaxFrameBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endPoint);

        Socket socket = endPoint switch
        {
            UnixDomainSocketEndPoint => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified),
            IPEndPoint ip => new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            DnsEndPoint => new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true },
            _ => throw new NotSupportedException($"Unsupported guest channel endpoint type '{endPoint.GetType().FullName}'."),
        };

        try
        {
            await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            return new MelodyGuestChannelClient(stream, leaveOpen: false, maxFrameBytes);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Queries Melody guest telemetry (generation, display, services, and optional UI tree).
    /// </summary>
    /// <param name="includeUiTree">Whether to request the guest UI tree snapshot.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The parsed <see cref="GuestInspectResult"/>.</returns>
    public async Task<GuestInspectResult> InspectAsync(bool includeUiTree = false, CancellationToken cancellationToken = default)
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new GuestInspectRequestPayload(includeUiTree),
            McpJsonContext.Default.GuestInspectRequestPayload);

        JsonElement response = await SendRequestAsync("inspect", payload, cancellationToken).ConfigureAwait(false);
        return response.Deserialize(McpJsonContext.Default.GuestInspectResult)
            ?? throw new InvalidDataException("Guest channel 'inspect' returned null payload.");
    }

    /// <summary>
    /// Reads the latest messages of PID 1, System, the kernel and the services that the guest stored for a boot.
    /// </summary>
    /// <param name="boot">0 for the running boot, -1 for the one before.</param>
    /// <param name="warningsOnly">Whether to leave out the messages below a warning.</param>
    /// <param name="count">The maximum number of messages. The guest returns at most 1000.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The messages as text.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="boot"/> is positive or <paramref name="count"/> is less than 1.</exception>
    /// <exception cref="InvalidDataException">Thrown when the guest returns no text.</exception>
    public async Task<GuestLogsResult> LogsAsync(int boot = 0, bool warningsOnly = false, int count = 100, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(boot, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        JsonElement payload = JsonSerializer.SerializeToElement(
            new GuestLogsRequestPayload(boot, warningsOnly, count),
            McpJsonContext.Default.GuestLogsRequestPayload);

        JsonElement response = await SendRequestAsync("logs", payload, cancellationToken).ConfigureAwait(false);
        return response.Deserialize(McpJsonContext.Default.GuestLogsResult) is { Text: not null } result
            ? result
            : throw new InvalidDataException("Guest channel 'logs' returned no text.");
    }

    /// <summary>
    /// Stages and transfers a bounded set of host workspace files over the dev channel with path/symlink escape rejection
    /// and SHA-256 verification.
    /// </summary>
    /// <param name="workspaceRoot">The host workspace root directory.</param>
    /// <param name="relativePaths">Between 1 and 4096 portable relative file paths within <paramref name="workspaceRoot"/>.</param>
    /// <param name="maxTotalBytes">Maximum allowed aggregate raw byte size across all files.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The verified <see cref="GuestSyncResult"/>.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="relativePaths"/> is empty or invalid.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when any path attempts traversal or crosses a symlink/reparse point.</exception>
    /// <exception cref="InvalidDataException">Thrown when the total transfer exceeds <paramref name="maxTotalBytes"/> or guest SHA-256 verification fails.</exception>
    public async Task<GuestSyncResult> SyncFilesAsync(
        string workspaceRoot,
        IReadOnlyList<string> relativePaths,
        int maxTotalBytes = McpServerConfig.DefaultMaxSyncTotalBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(relativePaths);
        if (relativePaths.Count is < 1 or > 4096)
        {
            throw new ArgumentException("guest_sync requires between 1 and 4096 relative file paths.", nameof(relativePaths));
        }

        if (maxTotalBytes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes), maxTotalBytes, "maxTotalBytes must be positive.");
        }

        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<GuestSyncFileEntry>(relativePaths.Count);
        var expectedFiles = new Dictionary<string, (string Sha256, long Size)>(StringComparer.Ordinal);
        long cumulativeBytes = 0;

        foreach (string relPath in relativePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = SafePathValidator.ResolveAndValidateRelativeFile(workspaceRoot, relPath, out string normalizedRel);
            if (!seenPaths.Add(normalizedRel))
            {
                throw new ArgumentException($"Duplicate file path '{normalizedRel}' in guest_sync request.", nameof(relativePaths));
            }

            await using var file = SafePathValidator.OpenValidatedRead(workspaceRoot, normalizedRel);
            long length = file.Length;
            if (length > maxTotalBytes - cumulativeBytes)
            {
                throw new InvalidDataException($"Sync payload exceeds maximum allowed total size of {maxTotalBytes} bytes at '{normalizedRel}'.");
            }

            byte[] content = new byte[(int)length];
            await file.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
            if (await file.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
            {
                throw new InvalidDataException($"File '{normalizedRel}' changed size during guest_sync.");
            }
            cumulativeBytes += content.LongLength;
            if (cumulativeBytes > maxTotalBytes)
            {
                throw new InvalidDataException($"Sync payload exceeded maximum allowed total size of {maxTotalBytes} bytes.");
            }

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
            entries.Add(new GuestSyncFileEntry(normalizedRel, sha256, content.LongLength, Convert.ToBase64String(content)));
            expectedFiles[normalizedRel] = (sha256, content.LongLength);
        }

        string manifestSha256 = ComputeManifestSha256(entries);
        JsonElement payload = JsonSerializer.SerializeToElement(
            new GuestSyncRequestPayload(manifestSha256, entries),
            McpJsonContext.Default.GuestSyncRequestPayload);

        JsonElement response = await SendRequestAsync("sync", payload, cancellationToken).ConfigureAwait(false);
        GuestSyncResult result = response.Deserialize(McpJsonContext.Default.GuestSyncResult)
            ?? throw new InvalidDataException("Guest channel 'sync' returned null payload.");

        if (!result.Committed)
        {
            throw new InvalidDataException("Guest did not commit the synchronized staging tree.");
        }

        if (!string.Equals(result.ManifestSha256, manifestSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Guest manifest SHA-256 mismatch: expected '{manifestSha256}', got '{result.ManifestSha256}'.");
        }

        if (result.Files is null || result.Files.Count != expectedFiles.Count ||
            result.FileCount != entries.Count || result.TotalBytes != cumulativeBytes)
        {
            throw new InvalidDataException("Guest sync acknowledgment file count or total byte count mismatch.");
        }

        foreach (GuestSyncFileAck ack in result.Files)
        {
            if (ack is null || ack.RelativePath is null ||
                !expectedFiles.Remove(ack.RelativePath, out var expected) ||
                !string.Equals(expected.Sha256, ack.Sha256, StringComparison.OrdinalIgnoreCase) ||
                expected.Size != ack.SizeBytes)
            {
                throw new InvalidDataException($"Guest SHA-256/size verification failed for '{ack?.RelativePath}'.");
            }
        }

        return result;
    }

    /// <summary>
    /// Triggers an incremental Melody guest rebuild over the dev channel.
    /// </summary>
    /// <param name="target">Optional build target name.</param>
    /// <param name="restartAfterBuild">Whether to activate/restart the newly built generation after a successful build.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The <see cref="GuestRebuildResult"/> returned by the guest.</returns>
    public async Task<GuestRebuildResult> RebuildAsync(
        string? target = null,
        bool restartAfterBuild = true,
        CancellationToken cancellationToken = default)
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new GuestRebuildRequestPayload(target, restartAfterBuild),
            McpJsonContext.Default.GuestRebuildRequestPayload);

        JsonElement response = await SendRequestAsync("rebuild", payload, cancellationToken).ConfigureAwait(false);
        return response.Deserialize(McpJsonContext.Default.GuestRebuildResult)
            ?? throw new InvalidDataException("Guest channel 'rebuild' returned null payload.");
    }

    /// <summary>
    /// Writes the copy of the system that does not run, from another disk of the guest, and restarts the guest to try it once.
    /// </summary>
    /// <param name="disk">The disk with the new version, by its name in the guest, such as <c>/dev/vdb</c>.</param>
    /// <param name="extraArguments">Kernel parameters to add to those of the new version, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">A cancellation token. The guest goes on without an answer.</param>
    /// <returns>The answer of the guest. It restarts only after a success.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="disk"/> is empty.</exception>
    /// <exception cref="InvalidDataException">Thrown when the guest returns no result.</exception>
    public async Task<GuestUpdateResult> UpdateAsync(string disk, string? extraArguments = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(disk);
        JsonElement payload = JsonSerializer.SerializeToElement(new GuestUpdateRequestPayload(disk, extraArguments), McpJsonContext.Default.GuestUpdateRequestPayload);
        JsonElement response = await SendRequestAsync("update", payload, cancellationToken).ConfigureAwait(false);
        return response.Deserialize(McpJsonContext.Default.GuestUpdateResult)
            ?? throw new InvalidDataException("Guest channel 'update' returned null payload.");
    }

    /// <summary>
    /// Computes the deterministic SHA-256 digest over a list of staged file entries.
    /// </summary>
    internal static string ComputeManifestSha256(IReadOnlyList<GuestSyncFileEntry> entries)
    {
        var sb = new StringBuilder();
        foreach (GuestSyncFileEntry entry in entries.OrderBy(e => e.RelativePath, StringComparer.Ordinal))
        {
            sb.Append(entry.RelativePath).Append(':').Append(entry.Sha256).Append(':')
                .Append(entry.SizeBytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Disposes the client and underlying stream unless <c>leaveOpen</c> was specified.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _isConnected = false;
        await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        if (!_leaveOpen)
        {
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore transport teardown errors on disposal.
            }
        }

        await _ioLock.WaitAsync().ConfigureAwait(false);
        _ioLock.Release();
        _lifetimeCts.Dispose();
        // Do not dispose the semaphore while canceled callers may still be unwinding.
    }

    private async Task<JsonElement> SendRequestAsync(string op, JsonElement? payload, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!_isConnected)
        {
            throw new IOException("Melody guest channel is disconnected.");
        }

        string id = $"g-{Interlocked.Increment(ref _nextRequestId)}";
        var requestEnvelope = new GuestChannelRequestEnvelope(ProtocolVersion, id, op, payload);
        byte[] bodyBytes = JsonSerializer.SerializeToUtf8Bytes(requestEnvelope, McpJsonContext.Default.GuestChannelRequestEnvelope);

        if (bodyBytes.Length > _maxFrameBytes)
        {
            throw new InvalidDataException($"Guest channel request frame ({bodyBytes.Length} bytes) exceeds maximum allowed frame size ({_maxFrameBytes} bytes).");
        }

        byte[] header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)bodyBytes.Length);

        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        CancellationToken token = operationCts.Token;
        bool acquired = false;
        bool started = false;
        bool completed = false;
        try
        {
            await _ioLock.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_isConnected) throw new IOException("Melody guest channel is disconnected.");
            token.ThrowIfCancellationRequested();
            started = true;
            await _stream.WriteAsync(header, token).ConfigureAwait(false);
            await _stream.WriteAsync(bodyBytes, token).ConfigureAwait(false);
            await _stream.FlushAsync(token).ConfigureAwait(false);

            (byte[] responseBuffer, int responseLength) = await ReadFrameAsync(header, token).ConfigureAwait(false);
            GuestChannelResponseEnvelope response;
            try
            {
                response = JsonSerializer.Deserialize(
                    responseBuffer.AsSpan(0, responseLength),
                    McpJsonContext.Default.GuestChannelResponseEnvelope)
                    ?? throw new InvalidDataException("Received null guest channel response frame.");
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(responseBuffer);
            }

            if (response.Version != ProtocolVersion)
            {
                throw new InvalidDataException($"Unsupported guest channel protocol version {response.Version}.");
            }

            if (!string.Equals(response.Id, id, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Guest channel response ID mismatch: expected '{id}', received '{response.Id}'.");
            }

            if (!response.Ok)
            {
                completed = true;
                throw new InvalidOperationException($"Guest channel operation '{op}' failed: {response.Error ?? "unknown error"}");
            }

            if (response.Payload is not { ValueKind: JsonValueKind.Object } result)
            {
                throw new InvalidDataException("Guest channel response is missing an object payload.");
            }
            completed = true;
            return result;
        }
        catch (OperationCanceledException) when (Volatile.Read(ref _disposed) != 0 && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(MelodyGuestChannelClient));
        }
        finally
        {
            // Once I/O starts, cancellation or malformed framing invalidates the
            // request/response boundary. Never consume a stale reply on a later call.
            if (started && !completed) _isConnected = false;
            if (acquired) _ioLock.Release();
        }
    }

    private async Task<(byte[] Buffer, int Length)> ReadFrameAsync(byte[] lengthPrefix, CancellationToken cancellationToken)
    {
        await ReadExactlyAsync(lengthPrefix, cancellationToken).ConfigureAwait(false);

        uint frameLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthPrefix);
        if (frameLength == 0 || frameLength > (uint)_maxFrameBytes)
        {
            _isConnected = false;
            throw new InvalidDataException($"Invalid guest channel frame length {frameLength} (allowed 1..{_maxFrameBytes}).");
        }

        byte[] payload = ArrayPool<byte>.Shared.Rent((int)frameLength);
        try
        {
            await ReadExactlyAsync(payload.AsMemory(0, (int)frameLength), cancellationToken).ConfigureAwait(false);
            return (payload, (int)frameLength);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(payload);
            throw;
        }
    }

    private async Task ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await _stream.ReadAsync(buffer.Slice(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                _isConnected = false;
                throw new EndOfStreamException("Melody guest channel stream closed unexpectedly.");
            }

            offset += read;
        }
    }
}
