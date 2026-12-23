// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Services;

/// <summary>A service on a machine: its connections are sockets, and its messages go to the log.</summary>
internal sealed class MachinePlatform : ServicePlatform
{
    internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd connection, int maxAttachments)
    {
        try
        {
            return new PacketTransport(loop, connection, maxAttachments);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments)
    {
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        return (CreateTransport(loop, own, maxAttachments), other);
    }

    internal override void Report(string service, LogLevel level, string message, Exception? exception = null)
    {
        Logger log = LogManager.GetLogger(service);
        switch (level)
        {
            case LogLevel.Warn: log.Warn(exception, message); break;
            case LogLevel.Fatal: log.Fatal(exception, message); break;
            default: log.Error(exception, message); break;
        }
    }

    internal override void SetLogLevel(string logger, LogLevel level) => SystemLog.SetLevel(logger, level);
}
