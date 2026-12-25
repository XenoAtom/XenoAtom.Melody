// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.Remote;

/// <summary>
/// Opens connections to a machine: TCP, then TLS 1.3 in which both sides show the key that the other one knows. HTTP and WebSockets only get connections from here, so nothing is sent before the check
/// of the key of the machine.
/// </summary>
internal sealed class DeviceLink : IDisposable
{
    // The host is never resolved: ConnectAsync decides where a connection goes.
    private static readonly Uri s_baseAddress = new("http://melody/");

    private static readonly TimeSpan s_firstPause = TimeSpan.FromMilliseconds(50), s_lastPause = TimeSpan.FromSeconds(1);

    // A machine that still boots takes the connection of QEMU and does not answer. So the first attempts end soon.
    private static readonly TimeSpan s_firstTimeout = TimeSpan.FromSeconds(1), s_lastTimeout = TimeSpan.FromSeconds(5);

    /// <summary>After this time without a machine an attempt ends. The next call begins another one.</summary>
    private static readonly TimeSpan s_maxTime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often in a row the right machine has to close a connection without an answer before it counts as a refusal. TLS 1.3 tells this side about its own certificate only in this way, and a
    /// service that is just being stopped does it once too.
    /// </summary>
    private const int MaxClosed = 4;

    /// <summary>How often a connection is opened that ends before TLS has worked.</summary>
    private const int MaxResets = 6;

    /// <summary>After this time without an answer of its last address, the machine is also looked for in the network.</summary>
    private static readonly TimeSpan s_timeForLastAddress = TimeSpan.FromMilliseconds(300);

    /// <summary>How many addresses are tried at the same time. In the network, everybody can name as many as they like.</summary>
    private const int MaxConnections = 16;

    /// <summary>How long an address that the network has named keeps its place. A stranger can accept a connection and then say nothing.</summary>
    private static readonly TimeSpan s_timeForFoundAddress = TimeSpan.FromSeconds(2);

    // TLS 1.3 on macOS: see XenoAtom.Melody.Remote.targets, which switches it on for a program that is built with this library. This is for the others, such as a script in PowerShell. It works as long as
    // the process has not used TLS before.
    static DeviceLink()
    {
        if (OperatingSystem.IsMacOS()) AppContext.SetSwitch("System.Net.Security.UseNetworkFramework", true);
    }

    private readonly PcKey _key;
    private readonly Func<string?> _getEnd;
    private readonly DeviceSearch? _search;
    private readonly DeviceStore? _store;
    private readonly HttpClient _http;
    private volatile KnownDevice _device;
    private volatile string? _lastFailure;

    /// <summary>Creates the link. It connects nothing.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="key">The key of this PC.</param>
    /// <param name="getEnd">Tells why the machine will never answer, or <see langword="null"/>.</param>
    /// <param name="finder">Finds the machine when it has another address now, or <see langword="null"/> for one that keeps its address.</param>
    /// <param name="store">Remembers the new address, or <see langword="null"/>.</param>
    internal DeviceLink(KnownDevice device, PcKey key, Func<string?> getEnd, DeviceFinder? finder = null, DeviceStore? store = null)
    {
        _device = device;
        _key = key;
        _getEnd = getEnd;
        _search = finder is null ? null : new DeviceSearch(finder, device.MachineKey);
        _store = store;
        _http = new HttpClient(CreateHandler(new Attempt())) { BaseAddress = s_baseAddress, Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>What one attempt has seen.</summary>
    private sealed class Attempt
    {
        /// <summary>Whether TLS has worked, so it is the right machine.</summary>
        internal volatile bool IsConnected;
    }

    /// <summary>Gets the machine, with the address where it was reached last.</summary>
    internal KnownDevice Device => _device;

    /// <summary>Gets whether it finds the machine when it has another address now.</summary>
    internal bool CanFind => _search is not null;

    /// <summary>Gets the only version of TLS. A test on macOS changes it, because .NET has no server for TLS 1.3 there.</summary>
    internal static SslProtocols Protocol { get; set; } = SslProtocols.Tls13;

    /// <summary>Gets why there is no connection yet, or <see langword="null"/> when the last attempt has worked.</summary>
    internal string? LastFailure => _lastFailure;

    public void Dispose()
    {
        _search?.Dispose();
        _http.Dispose();
    }

    /// <summary>Opens a contract. It tries again until the machine answers, or refuses this PC.</summary>
    /// <exception cref="JsonRpcException">The machine refuses, or it will never answer.</exception>
    internal async ValueTask<IJsonRpcTransport> OpenAsync(string contract, int version, CancellationToken cancellationToken) =>
        new JsonRpcWebSocketTransport(await OpenWebSocketAsync($"rpc/{Uri.EscapeDataString(contract)}?version={version}", $"{contract} {version}", cancellationToken).ConfigureAwait(false));

    /// <summary>Opens a WebSocket. It tries again until the machine answers, or refuses this PC.</summary>
    /// <param name="path">The address on the machine.</param>
    /// <param name="name">What it is, for an error.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>The WebSocket. The caller disposes it.</returns>
    /// <exception cref="JsonRpcException">The machine refuses, or it will never answer.</exception>
    internal async Task<WebSocket> OpenWebSocketAsync(string path, string name, CancellationToken cancellationToken)
    {
        var address = new Uri($"ws://melody/{path}");
        long start = TimeProvider.System.GetTimestamp();
        TimeSpan pause = s_firstPause;
        int closed = 0;
        _lastFailure ??= "it has not answered yet";
        for (int i = 0; ; i++)
        {
            var attempt = new Attempt();
            var webSocket = new ClientWebSocket();
            // Finds a machine that has disappeared. The machine does the same with this PC.
            webSocket.Options.KeepAliveInterval = TimeSpan.FromSeconds(5);
            webSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            webSocket.Options.CollectHttpResponseDetails = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(i < 5 ? s_firstTimeout : s_lastTimeout);
                using var handler = new HttpMessageInvoker(CreateHandler(attempt));
                await webSocket.ConnectAsync(address, handler, timeout.Token).ConfigureAwait(false);
                _lastFailure = null;
                return webSocket;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                webSocket.Dispose();
                // Another computer can have the last address of the machine now.
                if (FindRefusal(exception) is { } refusal && _search is not { Current.CanFindMore: true }) throw refusal;
                if (webSocket.HttpStatusCode == HttpStatusCode.ServiceUnavailable)
                    throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"{_device.Name} has too many open connections. Close some of the programs that use it.");
                if (webSocket.HttpStatusCode is not 0) throw new JsonRpcException(JsonRpcErrorCodes.InvalidRequest, $"{_device.Name} does not accept a WebSocket for {name}: HTTP status {(int)webSocket.HttpStatusCode}.");

                _lastFailure = Describe(exception);
                closed = attempt.IsConnected && exception is not OperationCanceledException ? closed + 1 : 0;
                if (closed == MaxClosed) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"{_device.Name} does not let this PC in. It is paired with another key than {_key.Hash[..12]}…, the one of this PC.");
                if (_getEnd() is { } end) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, end);
                if (TimeProvider.System.GetElapsedTime(start) > s_maxTime) throw new IOException(_lastFailure, exception);
            }
            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            pause = pause * 2 < s_lastPause ? pause * 2 : s_lastPause;
        }
    }

    /// <summary>Sends a file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <exception cref="MelodyDeviceException">The machine does not take it.</exception>
    /// <exception cref="HttpRequestException">The connection has failed.</exception>
    internal async Task SendFileAsync(RemoteFile file, CancellationToken cancellationToken)
    {
        using HttpContent body = file.Open();
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using HttpResponseMessage response = await _http.PutAsync($"files/{file.Sha256}", body, cancellationToken).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return;
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw new MelodyDeviceException($"{_device.Name} does not take a file of {file.Length} bytes: {text}", $"'melody services log melody.devlink --device {_device.Name}' tells more.");
    }

    /// <summary>Gets a picture of the screen.</summary>
    /// <param name="surface">The number of a surface, or <see langword="null"/> for the screen.</param>
    /// <param name="quiet">How long the screen must not have changed before.</param>
    /// <param name="maxTime">How long it can take.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <exception cref="MelodyDeviceException">The machine has no picture, or does not answer.</exception>
    internal async Task<ScreenCapture> GetPictureAsync(int? surface, TimeSpan quiet, TimeSpan maxTime, CancellationToken cancellationToken)
    {
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(maxTime);
        var parameters = new List<string>();
        if (surface is { } number) parameters.Add(string.Create(CultureInfo.InvariantCulture, $"surface={number}"));
        if (quiet > TimeSpan.Zero) parameters.Add(string.Create(CultureInfo.InvariantCulture, $"quiet={Math.Ceiling(quiet.TotalMilliseconds)}"));
        try
        {
            using HttpResponseMessage response = await _http.GetAsync($"screen.png?{string.Join('&', parameters)}", time.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new MelodyDeviceException($"{_device.Name} gives no picture: {await response.Content.ReadAsStringAsync(time.Token).ConfigureAwait(false)}",
                    "'melody call melody.display/listSurfaces' lists the surfaces, and 'melody services why melody.display' tells why the display does not run.");
            }
            byte[] png = await response.Content.ReadAsByteArrayAsync(time.Token).ConfigureAwait(false);
            if (!PpmToPngConverter.TryReadPngDimensions(png, out int width, out int height)) throw new InvalidDataException("the picture is not a PNG file");
            bool? isQuiet = response.Headers.TryGetValues("Melody-Quiet", out IEnumerable<string>? values) ? values.Single() == "true" : null;
            return new ScreenCapture(width, height, png) { IsQuiet = isQuiet };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            throw new MelodyDeviceException($"{_device.Name} gives no picture: {FindRefusal(exception)?.Message ?? $"{Describe(exception)}."}", $"'melody services log melody.devlink --device {_device.Name}' tells more.", exception);
        }
    }

    /// <summary>Finds the innermost reason, in one line.</summary>
    internal static string Describe(Exception exception)
    {
        if (exception is OperationCanceledException) return "it did not answer in time";
        while (exception.InnerException is { } inner) exception = inner;
        return exception.Message.Split('\n')[0].Trim().TrimEnd('.');
    }

    /// <summary>Finds why a machine is not the right one, or does not let this PC in. To try again does not help then.</summary>
    internal static JsonRpcException? FindRefusal(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is JsonRpcException refusal) return refusal;
        }
        return null;
    }

    /// <summary>Goes on with another address, and remembers it.</summary>
    /// <param name="device">The machine, with the address where it was reached.</param>
    internal void Move(KnownDevice device)
    {
        _device = device;
        _store?.Move(device);
    }

    private SocketsHttpHandler CreateHandler(Attempt attempt) => new()
    {
        ConnectCallback = async (_, cancellationToken) => await ConnectAsync(attempt, cancellationToken).ConfigureAwait(false),
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ActivityHeadersPropagator = null,
        MaxConnectionsPerServer = 4,
        MaxResponseHeadersLength = 16,
    };

    /// <summary>Connects with the last address of the machine. When it does not answer at once, it also connects with each one that the network names. The first one with the right key wins.</summary>
    private async Task<Stream> ConnectAsync(Attempt attempt, CancellationToken cancellationToken)
    {
        KnownDevice device = _device;
        if (_search is null) return await ConnectAsync(device, attempt, cancellationToken).ConfigureAwait(false);

        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<Stream> last = ConnectAsync(device, attempt, ended.Token);
        var connections = new Dictionary<Task<Stream>, KnownDevice> { [last] = device };
        var tried = new HashSet<IPEndPoint>();
        Task silence = Task.Delay(s_timeForLastAddress, ended.Token);
        try
        {
            while (true)
            {
                // An expired attempt is not evidence that the old address belongs to another machine.
                cancellationToken.ThrowIfCancellationRequested();
                DeviceSearch.Result found = _search.Current;
                foreach (IPEndPoint endPoint in found.EndPoints)
                {
                    if (connections.Count >= MaxConnections) break;
                    if (!tried.Add(endPoint)) continue;
                    KnownDevice moved = device with { Address = endPoint.Address.ToString(), Port = endPoint.Port };
                    connections.Add(ConnectToFoundAsync(moved), moved);
                }

                if (connections.Count == 0)
                {
                    // Its failure. Those of the other addresses say nothing about the machine.
                    if (!found.CanFindMore) return await last.ConfigureAwait(false);

                    // The first answer of the network can still come. But another connection that has reached the machine ends the search for all.
                    _search.Start();
                }
                Task first = await Task.WhenAny([.. connections.Keys, found.Replaced, silence]).ConfigureAwait(false);
                if (first is Task<Stream> connection && connections.Remove(connection, out KnownDevice? reached))
                {
                    if (connection.IsCompletedSuccessfully)
                    {
                        _search.Reset();
                        if (reached != device) Move(reached);
                        return await connection.ConfigureAwait(false);
                    }
                    await ((Task)connection).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    _search.Start();
                }
                else if (first == silence)
                {
                    _search.Start();
                    silence = Task.Delay(Timeout.Infinite, ended.Token);
                }
            }
        }
        finally
        {
            await ended.CancelAsync().ConfigureAwait(false);
            foreach (Task<Stream> connection in connections.Keys) await CloseAsync(connection).ConfigureAwait(false);
        }

        async Task<Stream> ConnectToFoundAsync(KnownDevice moved)
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ended.Token);
            time.CancelAfter(s_timeForFoundAddress);
            return await ConnectAsync(moved, attempt, time.Token).ConfigureAwait(false);
        }

        static async Task CloseAsync(Task<Stream> connection)
        {
            await ((Task)connection).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection.IsCompletedSuccessfully) await (await connection.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Connects with one address.</summary>
    private async Task<Stream> ConnectAsync(KnownDevice device, Attempt attempt, CancellationToken cancellationToken)
    {
        for (int i = 1; ; i++)
        {
            try
            {
                return await ConnectOnceAsync(device, attempt, cancellationToken).ConfigureAwait(false);
            }
            // The network of QEMU keeps only one connection waiting (listen(1) of libslirp). macOS resets others that are opened at the same time, and the machine never sees them. Nothing was sent yet, so
            // another one does no harm.
            catch (Exception exception) when (OperatingSystem.IsMacOS() && i < MaxResets && exception.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionReset })
            {
                await Task.Delay(Random.Shared.Next(10, 50) * i, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<Stream> ConnectOnceAsync(KnownDevice device, Attempt attempt, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SslStream? stream = null;
        bool isOther = false;
        try
        {
            await socket.ConnectAsync(device.Address, device.Port, cancellationToken).ConfigureAwait(false);
            stream = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = device.Name,
                EnabledSslProtocols = Protocol,
                ClientCertificateContext = SslStreamCertificateContext.Create(_key.Certificate, additionalCertificates: null, offline: true),
                AllowTlsResume = false,
                AllowRenegotiation = false,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                // Only the key counts. But .NET builds the chain before it asks, and would download what a stranger names.
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    VerificationFlags = X509VerificationFlags.AllFlags,
                },
                RemoteCertificateValidationCallback = (_, certificate, _, _) => !(isOther = !PublicKeyHash.Matches(certificate, device.MachineKey)),
            }, cancellationToken).ConfigureAwait(false);
            attempt.IsConnected = true;
            return OperatingSystem.IsMacOS() ? new MacOSTlsStream(stream, socket) : stream;
        }
        catch (Exception exception)
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false); // Also on macOS, because the handshake has failed: see MacOSTlsStream.End.
            socket.Dispose();
            if (isOther) throw new JsonRpcException(JsonRpcErrorCodes.Denied, $"The computer at {device.Address}:{device.Port} is not {device.Name}: it has another key. Nothing was sent to it.", exception);
            throw;
        }
    }
}
