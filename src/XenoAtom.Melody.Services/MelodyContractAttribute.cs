// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes an interface a contract: what a service offers to others. The build writes its client, its service side and its description.
/// </summary>
/// <param name="name">The name, for example <c>sample.clock</c>.</param>
/// <param name="version">The major version, from 1. A change that would break a client needs a new one.</param>
public sealed class MelodyContractAttribute(string name, int version) : JsonRpcContractAttribute(name, version);
