// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The permission that a client needs for a method of a contract. Without it, the call fails with <see cref="JsonRpcErrorCodes.Denied"/>, before its parameters are read.
/// </summary>
/// <param name="name">The name inside of the contract: <c>set</c> in the contract <c>sample.clock</c> is the permission <c>sample.clock/set</c>.</param>
/// <param name="level">How much harm the permission can do.</param>
/// <remarks>A service that calls the method asks for the permission by that: the build finds the call and writes it into <c>service.json</c>.</remarks>
public sealed class RequiresPermissionAttribute(string name, PermissionLevel level) : JsonRpcPermissionAttribute(name)
{
    /// <summary>Gets how much harm the permission can do.</summary>
    public PermissionLevel Level { get; } = level;
}
