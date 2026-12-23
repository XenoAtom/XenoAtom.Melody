// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes an interface an object: a method of a contract returns it, and the client then calls the methods of this one instance, such as an open file or a surface on the screen.
/// </summary>
/// <remarks>
/// <para>The interface has <see cref="IAsyncDisposable"/> as its only base, and methods like those of a contract. It belongs to the contract that returns it, whose <see cref="JsonRpcContractAttribute.MaxAttachments"/> must be at least 1.</para>
/// <para>Each object has a connection of its own. The service returns a new instance for each call, and its <see cref="IAsyncDisposable.DisposeAsync"/> is called once when the client has disposed the object or has ended.</para>
/// <para>When the service ends, the object ends too, and its calls fail with <see cref="JsonRpcErrorCodes.Unavailable"/>. The client asks the new process for a new one.</para>
/// </remarks>
public sealed class MelodyObjectAttribute : JsonRpcObjectAttribute;
