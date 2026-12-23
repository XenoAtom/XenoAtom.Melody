// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services;

/// <summary>What is different for a <see cref="ServiceHost"/> on a machine and in a test.</summary>
internal abstract class ServicePlatform
{
    /// <summary>Gets the clock whose timers fire on the loop.</summary>
    internal virtual TimeProvider GetTime(ServiceLoop loop) => loop.Time;

    /// <summary>Creates the service.</summary>
    internal virtual object CreateService(MelodyServiceInfo service, ServiceContext context) => service.CreateService(context);

    /// <summary>Creates the transport of a connection that came with a message.</summary>
    /// <param name="loop">The loop that reads.</param>
    /// <param name="connection">The connection. The transport owns it, also when this method fails.</param>
    /// <param name="maxAttachments">How many descriptors one message can carry.</param>
    internal abstract IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd connection, int maxAttachments);

    /// <summary>Creates a new connection.</summary>
    /// <param name="loop">The loop that reads this side.</param>
    /// <param name="maxAttachments">How many descriptors one message can carry.</param>
    /// <returns>This side, and the other one, which can travel with a message.</returns>
    internal abstract (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments);

    /// <summary>Creates the connection of an object that a method returns, for <see cref="JsonRpcOptions.CreateObjectPair"/>.</summary>
    internal (IJsonRpcTransport Own, IDisposable ForPeer) CreateObjectPair(ServiceLoop loop) => CreatePair(loop, UnixSocket.MaxRightsFds);

    /// <summary>Opens the connection of an object that a method has returned, for <see cref="JsonRpcOptions.OpenObject"/>.</summary>
    internal IJsonRpcTransport OpenObject(ServiceLoop loop, IDisposable end) => CreateTransport(loop, (OwnedFd)end, UnixSocket.MaxRightsFds);

    /// <summary>Tells the developer what has happened in a service.</summary>
    internal abstract void Report(string service, LogLevel level, string message, Exception? exception = null);

    /// <summary>Changes which messages are logged.</summary>
    internal virtual void SetLogLevel(string logger, LogLevel level)
    {
    }

    /// <summary>Tells why a service or an app cannot open a contract.</summary>
    internal virtual string DescribeMissing(string id, bool isApp, Type type, JsonRpcContractInfo contract) => isApp
        ? $"The app '{id}' cannot open {contract.Name}, because no service of this machine offers it."
        : $"The service '{id}' cannot open {contract.Name}. Either {type.Name} is not a parameter of its constructor, or no service of this machine offers it.";

    /// <summary>
    /// Gets how many descriptors one message of a contract can carry: none, or as many as the kernel allows, because a group of calls has those of all its calls.
    /// The library checks the limit of each method.
    /// </summary>
    internal static int GetMaxAttachments(JsonRpcContractInfo contract) => contract.MaxAttachments == 0 ? 0 : UnixSocket.MaxRightsFds;
}
