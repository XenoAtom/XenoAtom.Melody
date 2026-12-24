// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Who opens connections: a process of a service, or System itself.</summary>
/// <param name="id">The id of the service, for <see cref="ServiceCaller.Component"/>.</param>
/// <param name="user">The id of its user.</param>
/// <param name="contracts">The contracts that it can open, or <see langword="null"/> for all that the machine has then, with all their permissions.</param>
internal sealed class BrokerClient(string id, uint user, ContractRight[]? contracts)
{
    /// <summary>Creates the client for a process of a service.</summary>
    /// <param name="id">The id of the service.</param>
    /// <param name="rights">What the image grants to it.</param>
    internal BrokerClient(string id, ServiceRights rights) : this(id, rights.UserId, rights.AllContracts ? null : rights.Contracts)
    {
    }

    internal string Id => id;

    /// <summary>Gets whether it is System, which gives a provider what it needs before the other clients reach it. See <see cref="ConnectionBroker.HoldClients"/>.</summary>
    internal bool PreparesProviders { get; init; }

    /// <summary>
    /// Gets whether it passes the calls of the paired PCs on, and knows the key of each one. For a contract where it matters who calls, only the PC counts then, because all of them come over this client.
    /// What another client says about a PC does not count.
    /// </summary>
    internal bool RelaysPcs => contracts is null && id == "melody.devlink";

    /// <summary>Gets or sets how many connections it has. Only for <see cref="ConnectionBroker"/>.</summary>
    internal int ConnectionCount { get; set; }

    /// <summary>Gets or sets what it can use of each turn of System's loop, with all its connections to System together. Only for <see cref="ConnectionBroker"/>.</summary>
    internal LoopShare? Share { get; set; }

    /// <summary>Gets what the provider learns about the client.</summary>
    /// <param name="contract">The name of the contract.</param>
    /// <param name="major">Its major version.</param>
    /// <param name="provided">What the provider says about the contract, or <see langword="null"/> when nobody offers it.</param>
    /// <returns>The caller with its permissions for this contract and for no other one, or <see langword="null"/> if it may not open the contract.</returns>
    internal ServiceCaller? GetCaller(string contract, int major, ProvidedContract? provided)
    {
        IEnumerable<string>? permissions = contracts is null
            ? provided?.Permissions.Keys ?? Enumerable.Empty<string>()
            : Array.Find(contracts, right => right.Contract == contract && right.Major == major)?.Permissions;

        // The same text as in [RequiresPermission], which does not have the version.
        return permissions is null ? null : new ServiceCaller(id, user, [.. permissions.Select(permission => $"{contract}{ServiceRule.PermissionSeparator}{permission}")]);
    }
}
