// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The first version of a contract.</summary>
[MelodyContract(TwoVersions.Id, 1)]
public interface IName
{
    [Idempotent]
    Task<string> GetAsync(CancellationToken cancellationToken = default);

    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>The second version, which a client of the first one cannot call: its method has another parameter.</summary>
[MelodyContract(TwoVersions.Id, 2)]
public interface IName2
{
    [Idempotent]
    Task<string> GetAsync(bool withOwner, CancellationToken cancellationToken = default);

    [RequiresPermission("set", PermissionLevel.Restricted)]
    Task SetAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>A service that offers both versions.</summary>
[MelodyService(Id)]
internal sealed class TwoVersions : IName, IName2
{
    internal const string Id = "test.name";

    private string _name = "", _owner = "";

    public Task<string> GetAsync(CancellationToken cancellationToken) => GetAsync(withOwner: false, cancellationToken);

    public Task<string> GetAsync(bool withOwner, CancellationToken cancellationToken) => Task.FromResult(withOwner ? $"{_name}, set by {_owner}" : _name);

    public Task SetAsync(string name, CancellationToken cancellationToken)
    {
        (_name, _owner) = (name, ServiceCaller.Current!.Component);
        return Task.CompletedTask;
    }
}
