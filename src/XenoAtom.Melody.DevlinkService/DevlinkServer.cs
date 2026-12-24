// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// The server for the paired PCs: HTTP/1.1 over TLS 1.3, and nothing before the check of the key. <c>/rpc/&lt;contract&gt;?version=1</c> is a WebSocket with the messages of a contract, and
/// <c>/tunnel</c> one for <see cref="TunnelServer"/>. <c>PUT /files/&lt;sha256&gt;</c> stores a file, and <c>GET /screen.png</c> is a picture of the screen.
/// </summary>
/// <remarks>Everything here runs on the thread pool.</remarks>
internal sealed class DevlinkServer
{
    /// <summary>The port in each machine.</summary>
    internal const int Port = 7700;

    /// <summary>How many contracts can be open. System allows 128 connections of one service.</summary>
    internal const int MaxOpenContracts = 100;

    private const int MaxContractLength = 200;

    /// <summary>The header that tells whether the screen has not changed for the time of the request.</summary>
    private const string QuietHeader = "Melody-Quiet";

    /// <summary>How much of a connection waits in memory. Without a limit of its own it would be 1 MiB, also for somebody who has not shown a key.</summary>
    private const int MaxReadBuffer = 128 * 1024;

    private static readonly TimeSpan s_handshakeTimeout = TimeSpan.FromSeconds(5);

    // Finds a PC that sleeps or has lost its cable. The PC does the same with the machine.
    private static readonly TimeSpan s_keepAlive = TimeSpan.FromSeconds(5), s_keepAliveTimeout = TimeSpan.FromSeconds(15);

    private readonly DevlinkSettings _settings;
    private readonly FileStore _files;
    private readonly PairedPcs _pcs;
    private readonly SessionList _sessions;
    private readonly ScreenPictures _pictures;
    private readonly Func<string, int, RelayedPc?, CancellationToken, Task<IJsonRpcTransport>> _open;
    private readonly Logger _log;
    private readonly RefusalLog _refusals;
    private readonly CancellationTokenSource _stopping = new();
    private readonly X509Certificate2 _certificate;
    private readonly SslStreamCertificateContext _certificateContext;
    private readonly WebApplication _app;
    private int _openContracts;

    /// <summary>Creates the server. It does not listen before <see cref="StartAsync"/>.</summary>
    /// <param name="settings">The keys, without which there is no server, and where to listen.</param>
    /// <param name="files">Stores the files.</param>
    /// <param name="pcs">Tells which PCs get in.</param>
    /// <param name="sessions">Learns which of them are connected.</param>
    /// <param name="open">Opens a contract by its name and its major version, for a PC or for the service itself.</param>
    /// <param name="tunnels">Connects the PC with the process of a service.</param>
    /// <param name="log">The log of the service.</param>
    internal DevlinkServer(DevlinkSettings settings, FileStore files, PairedPcs pcs, SessionList sessions, Func<string, int, RelayedPc?, CancellationToken, Task<IJsonRpcTransport>> open, TunnelServer tunnels, Logger log)
    {
        _settings = settings;
        _files = files;
        _pcs = pcs;
        _sessions = sessions;
        _pictures = new ScreenPictures((contract, version, cancellationToken) => open(contract, version, null, cancellationToken));
        _open = open;
        Tunnels = tunnels;
        _log = log;
        _refusals = new RefusalLog(log);
        PairingFile pairing = settings.Pairing ?? throw new ArgumentException("Without the keys, nobody could be let in.", nameof(settings));
        _certificate = pairing.CreateCertificate();
        _certificateContext = SslStreamCertificateContext.Create(_certificate, additionalCertificates: null, offline: true); // Once, and not for each stranger.

        // Without the configuration of the environment, which could open another door.
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(Configure);
        builder.Services.Configure<SocketTransportOptions>(static options => options.MaxReadBufferSize = MaxReadBuffer);
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Run(HandleAsync);
    }

    /// <summary>Gets the limits of the connections.</summary>
    internal ConnectionGate Gate { get; } = new();

    /// <summary>Gets what serves <c>/tunnel</c>.</summary>
    internal TunnelServer Tunnels { get; }

    /// <summary>Gets where the server listens.</summary>
    internal IPEndPoint EndPoint { get; private set; } = null!;

    /// <summary>Begins to listen.</summary>
    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await _app.StartAsync(cancellationToken).ConfigureAwait(false);
        string address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        EndPoint = new IPEndPoint(_settings.EndPoint?.Address ?? IPAddress.IPv6Any, new Uri(address).Port);
    }

    /// <summary>Tells each PC that the service stops, and ends the server.</summary>
    internal async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _app.StopAsync(cancellationToken).ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _certificate.Dispose();
    }

    private void Configure(KestrelServerOptions options)
    {
        options.AddServerHeader = false;
        // The gate counts a connection that has lost its place no longer, but its socket needs a moment to close. A WebSocket does not count here.
        options.Limits.MaxConcurrentConnections = ConnectionGate.MaxProven + ConnectionGate.MaxUnproven;
        options.Limits.MaxRequestBodySize = FileStore.MaxFileLength;
        options.Limits.MaxRequestLineSize = 2 * 1024;
        options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
        if (_settings.EndPoint is { } endPoint) options.Listen(endPoint, Listen);
        else options.ListenAnyIP(Port, Listen);
    }

    /// <summary>The order counts: a connection first gets its place, then it shows its key, and only then HTTP begins.</summary>
    private void Listen(ListenOptions options)
    {
        options.Protocols = HttpProtocols.Http1;
        options.Use(Gate.Enter);
        options.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = context => new ValueTask<SslServerAuthenticationOptions>(CreateTlsOptions(context.Connection)), HandshakeTimeout = s_handshakeTimeout });
        options.Use(Gate.Pass);
        options.Use(next => _sessions.Track(_pcs, next));
    }

    private SslServerAuthenticationOptions CreateTlsOptions(BaseConnectionContext connection) => new()
    {
        ServerCertificateContext = _certificateContext,
        EnabledSslProtocols = _settings.Protocol,
        ClientCertificateRequired = true,
        // A connection that resumes an earlier one would not show its certificate.
        AllowTlsResume = false,
        AllowRenegotiation = false,
        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
        // Only the key counts. But .NET builds the chain before it asks, and the certificate of a stranger can name an address from which it would download another one.
        CertificateChainPolicy = new X509ChainPolicy
        {
            DisableCertificateDownloads = true,
            RevocationMode = X509RevocationMode.NoCheck,
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            VerificationFlags = X509VerificationFlags.AllFlags,
        },
        RemoteCertificateValidationCallback = (_, certificate, _, _) => IsPaired(certificate, connection.RemoteEndPoint),
    };

    private bool IsPaired([NotNullWhen(true)] X509Certificate? certificate, EndPoint? address)
    {
        if (_pcs.Contains(certificate)) return true;
        _refusals.Add(address, certificate is null ? "has shown no key" : "has another key than the PCs that are paired");
        return false;
    }

    private async Task HandleAsync(HttpContext context)
    {
        try
        {
            if (ConnectionGate.IsOverLimit(context.Features.GetRequiredFeature<IConnectionItemsFeature>().Items))
            {
                context.Response.Headers.Connection = "close";
                await AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, $"This machine has {ConnectionGate.MaxProven} open connections with its PCs, and more are not possible. Close some of the tools that use it.").ConfigureAwait(false);
                return;
            }
            await (context.Request.Path.Value!.Split('/') switch
            {
                ["", "rpc", { Length: > 0 and <= MaxContractLength } contract] => OpenContractAsync(context, contract),
                ["", "files", { } hash] => StoreFileAsync(context, hash),
                ["", "tunnel"] => OpenTunnelAsync(context),
                ["", "screen.png"] => TakePictureAsync(context),
                _ => AnswerAsync(context, StatusCodes.Status404NotFound, "This address does not exist. There are /rpc/<contract>?version=1 and /tunnel for a WebSocket, PUT /files/<sha256> and GET /screen.png?surface=<n>&quiet=<ms>."),
            }).ConfigureAwait(false);
        }
        catch (Exception exception) when (context.RequestAborted.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            // The PC has gone in the middle of a request, or the service stops.
            _log.Debug($"A request has ended early: {exception.Message}");
        }
        catch (Exception exception)
        {
            _log.Error(exception, $"The request {context.Request.Method} {context.Request.Path} failed.");
            if (context.Response.HasStarted) context.Abort();
            else await AnswerAsync(context, StatusCodes.Status500InternalServerError, $"melody.devlink failed: {exception.Message} Its log tells more.").ConfigureAwait(false);
        }
    }

    private async Task OpenContractAsync(HttpContext context, string contract)
    {
        int version = 1;
        if (context.Request.Query.TryGetValue("version", out StringValues text) && (text is not [{ } digits] || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out version) || version < 1))
        {
            await AnswerAsync(context, StatusCodes.Status400BadRequest, "The version of a contract is a number from 1 on.").ConfigureAwait(false);
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await AnswerAsync(context, StatusCodes.Status400BadRequest, "A contract is opened with a WebSocket.").ConfigureAwait(false);
            return;
        }

        try
        {
            if (Interlocked.Increment(ref _openContracts) > MaxOpenContracts)
            {
                await AnswerAsync(context, StatusCodes.Status503ServiceUnavailable, $"The PCs of this machine have {MaxOpenContracts} open contracts, and more are not possible. Close some of the tools that use it.").ConfigureAwait(false);
                return;
            }

            RelayedPc pc = SessionList.GetPc(context.Features.GetRequiredFeature<IConnectionItemsFeature>().Items);
            IJsonRpcTransport service = await _open(contract, version, pc, context.RequestAborted).ConfigureAwait(false);
            await using (service.ConfigureAwait(false))
            {
                using WebSocket webSocket = await AcceptAsync(context).ConfigureAwait(false);
                await MessageCopier.RunAsync(webSocket, service, context.RequestAborted, _stopping.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _openContracts);
        }
    }

    private static Task<WebSocket> AcceptAsync(HttpContext context) => context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { KeepAliveInterval = s_keepAlive, KeepAliveTimeout = s_keepAliveTimeout });

    private async Task OpenTunnelAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await AnswerAsync(context, StatusCodes.Status400BadRequest, "A tunnel is opened with a WebSocket.").ConfigureAwait(false);
            return;
        }

        using WebSocket webSocket = await AcceptAsync(context).ConfigureAwait(false);
        await Tunnels.RunAsync(webSocket, context.RequestAborted, _stopping.Token).ConfigureAwait(false);
    }

    private async Task StoreFileAsync(HttpContext context, string hash)
    {
        if (context.Request.Method != HttpMethods.Put) await AnswerAsync(context, StatusCodes.Status405MethodNotAllowed, "A file can only be sent, with PUT.").ConfigureAwait(false);
        else if (!PublicKeyHash.IsValid(hash)) await AnswerAsync(context, StatusCodes.Status400BadRequest, "The name of a file is its SHA-256, as 64 hexadecimal digits in lower case.").ConfigureAwait(false);
        else if (context.Request.ContentLength is not { } length) await AnswerAsync(context, StatusCodes.Status411LengthRequired, "The request needs a Content-Length.").ConfigureAwait(false);
        else if (length > FileStore.MaxFileLength) await AnswerAsync(context, StatusCodes.Status413PayloadTooLarge, $"The file has {length} bytes. The machine accepts {FileStore.MaxFileLength} at most.").ConfigureAwait(false);
        else
        {
            try
            {
                await _files.StoreAsync(hash, context.Request.Body, length, context.RequestAborted).ConfigureAwait(false);
                context.Response.StatusCode = StatusCodes.Status201Created;
            }
            catch (InvalidDataException exception)
            {
                await AnswerAsync(context, StatusCodes.Status400BadRequest, exception.Message).ConfigureAwait(false);
            }
            catch (IOException exception) when (!context.RequestAborted.IsCancellationRequested && exception is not Microsoft.AspNetCore.Http.BadHttpRequestException)
            {
                await AnswerAsync(context, StatusCodes.Status507InsufficientStorage, exception.Message).ConfigureAwait(false);
            }
        }
    }

    private async Task TakePictureAsync(HttpContext context)
    {
        if (context.Request.Method != HttpMethods.Get)
        {
            await AnswerAsync(context, StatusCodes.Status405MethodNotAllowed, "A picture can only be read, with GET.").ConfigureAwait(false);
            return;
        }
        if (!TryGetNumber("surface", out int? surface) || !TryGetNumber("quiet", out int? quiet) || quiet > ScreenPictures.MaxWait.TotalMilliseconds)
        {
            await AnswerAsync(context, StatusCodes.Status400BadRequest, $"The 'surface' is a number of a surface, and 'quiet' are milliseconds, {ScreenPictures.MaxWait.TotalMilliseconds} at most.").ConfigureAwait(false);
            return;
        }

        ScreenPicture picture;
        try
        {
            picture = await _pictures.TakeAsync(surface, TimeSpan.FromMilliseconds(quiet ?? 0), context.RequestAborted).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            await AnswerAsync(context, exception.Code == JsonRpcErrorCodes.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status503ServiceUnavailable, exception.Message).ConfigureAwait(false);
            return;
        }
        using (picture)
        {
            context.Response.ContentType = "image/png";
            if (quiet is not null) context.Response.Headers[QuietHeader] = picture.IsQuiet ? "true" : "false";
            await context.Response.StartAsync(context.RequestAborted).ConfigureAwait(false); // An error from here on ends the connection, because no message can follow a part of a picture.
            await picture.WriteAsync(context.Response.BodyWriter, context.RequestAborted).ConfigureAwait(false);
        }

        bool TryGetNumber(string name, out int? number)
        {
            number = null;
            if (!context.Request.Query.TryGetValue(name, out StringValues text)) return true;
            if (text is not [{ } digits] || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int value)) return false;
            number = value;
            return true;
        }
    }

    private static Task AnswerAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message, context.RequestAborted);
    }
}
