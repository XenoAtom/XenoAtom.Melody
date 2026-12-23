// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>A connection between a program on the PC and the process of a service, for <see cref="IDeploy.OpenTunnelAsync"/>. On the PC, <c>MelodyDevice.OpenTunnelAsync</c> gives it as a stream.</summary>
/// <param name="Kind">What is at the end of the connection.</param>
/// <param name="Service">The id of the service.</param>
public sealed record TunnelRequest(TunnelKind Kind, string Service)
{
    /// <summary>Gets the debugger to start, only for <see cref="TunnelKind.Debugger"/>.</summary>
    public DebuggerStart? Debugger { get; init; }
}

/// <summary>What is at the end of a tunnel.</summary>
public enum TunnelKind
{
    /// <summary>
    /// The agent of Hot Reload in the service, which opens the connection itself. The call waits for it, also when the service does not run yet. Only the first process of a deployment with
    /// <see cref="Melody.Services.HotReloadSettings"/> has an agent. A service has one waiting tunnel: a new one ends the one before.
    /// </summary>
    HotReload = 0,

    /// <summary>The socket of .NET for profilers. Each call opens a new connection to it.</summary>
    Diagnostics = 1,

    /// <summary>
    /// The standard input and output of a debugger, which System starts beside the service. It ends with the tunnel and with the process of the service. While it runs, the service may stand still.
    /// A service has one debugger at a time.
    /// </summary>
    Debugger = 2,
}

/// <summary>A debugger for .NET, which runs on the machine beside the service that it looks into. An editor talks to it through its standard input and output.</summary>
/// <param name="Files">
/// The SHA-256 of a file with the list of its files, as JSON of <see cref="TunnelJson"/>: an array of <see cref="DeployedFile"/>. A debugger has hundreds of files, which are too many for one message. The
/// list and all its files have to be on the machine already, which <see cref="IDevlink.GetMissingFilesAsync"/> tells. All of them can be executed.
/// </param>
/// <param name="Program">The path of the program among the files.</param>
/// <param name="Arguments">Its arguments.</param>
public sealed record DebuggerStart(string Files, string Program, string[] Arguments)
{
    /// <summary>Gets whether the service starts again first, and waits for the debugger before its first code. Otherwise the debugger can look into the process that runs, when it has diagnostics.</summary>
    public bool FromStart { get; init; }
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
[JsonSerializable(typeof(DeployedFile[]))]
public sealed partial class TunnelJson : JsonSerializerContext;
