// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>A connection between a program on the PC and the process of a service, for <see cref="IDeploy.OpenTunnelAsync"/>. On the PC, <c>MelodyDevice.OpenTunnelAsync</c> gives it as a stream.</summary>
/// <param name="Kind">What is at the end of the connection.</param>
/// <param name="Service">The id of the service.</param>
public sealed record TunnelRequest(TunnelKind Kind, string Service);

/// <summary>What is at the end of a tunnel.</summary>
public enum TunnelKind
{
    /// <summary>
    /// The agent of Hot Reload in the service, which opens the connection itself. The call waits for it, also when the service does not run yet. When a tunnel waits, a deployed service also starts with its
    /// <see cref="Melody.Services.HotReloadSettings"/> after a failure. A service has one waiting tunnel: a new one ends the one before.
    /// </summary>
    HotReload = 0,

    /// <summary>The socket of .NET for profilers. Each call opens a new connection to it.</summary>
    Diagnostics = 1,
}

/// <summary>The first message of the machine in a tunnel, <c>{}</c> or an error. All later messages of both sides are bytes.</summary>
/// <param name="Error">Why there is no connection, or <see langword="null"/>.</param>
public sealed record TunnelAnswer(TunnelError? Error = null);

/// <summary>Why there is no connection.</summary>
/// <param name="Code">The <see cref="JsonRpcException.Code"/> of <see cref="IDeploy.OpenTunnelAsync"/>.</param>
/// <param name="Message">What is wrong, and what helps.</param>
public sealed record TunnelError(int Code, string Message);

/// <summary>The types of the first messages of a tunnel.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TunnelRequest))]
[JsonSerializable(typeof(TunnelAnswer))]
public sealed partial class TunnelJson : JsonSerializerContext;
