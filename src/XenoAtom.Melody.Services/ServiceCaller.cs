// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>The client that calls a method of a service. System has stated it when it connected both, so no message of the client can change it.</summary>
/// <param name="Component">The id of the service or app.</param>
/// <param name="User">The id of the user under which it runs.</param>
/// <param name="Permissions">What it may do, for example <c>sample.clock/set</c>. A method with a <see cref="RequiresPermissionAttribute"/> has already been checked.</param>
public sealed record ServiceCaller(string Component, uint User, string[] Permissions)
{
    /// <summary>Gets who calls, in a method of a contract and in what it awaits.</summary>
    /// <exception cref="InvalidOperationException">No client has called this code, for example in <see cref="ServiceContext.RunInBackground"/>.</exception>
    public static ServiceCaller Current => JsonRpcConnection.Current?.State as ServiceCaller
        ?? throw new InvalidOperationException("There is no caller: this code does not run in a method that a client has called.");

    /// <summary>
    /// Gets the paired PC for which <see cref="Component"/> passes the call on, or <see langword="null"/>. Only System knows it, and only for <c>melody.settings</c>. It is not public, so it never goes to
    /// another process.
    /// </summary>
    internal RelayedPc? Pc { get; init; }

    /// <summary>Checks a permission in the code of a method. <see cref="RequiresPermissionAttribute"/> is better when the whole method needs it.</summary>
    /// <param name="permission">The permission with the name of its contract, for example <c>sample.clock/set</c>.</param>
    /// <returns><see langword="true"/> if the caller has it.</returns>
    public bool HasPermission(string permission) => Permissions.AsSpan().Contains(permission);
}
