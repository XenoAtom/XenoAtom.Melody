// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What <c>melody.services</c> had for the settings before there was <c>melody.settings</c>, as a machine with an older image still offers it.</summary>
[MelodyContract("melody.services", 1, Json = typeof(EarlierServicesJson))]
public interface IEarlierServices
{
    [Idempotent]
    Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken = default);

    [Idempotent]
    [RequiresPermission("read-settings", PermissionLevel.Sensitive)]
    Task<EarlierSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken = default);

    [RequiresPermission("change-settings", PermissionLevel.Restricted)]
    Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken = default);
}

public sealed record EarlierSetting(string Name, string? Value, string Source, string Description, string? Problem = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ContractInfo[]))]
[JsonSerializable(typeof(EarlierSetting[]))]
public sealed partial class EarlierServicesJson : JsonSerializerContext;

internal sealed class EarlierServices : IEarlierServices
{
    internal EarlierSetting[] Settings { get; init; } = [];

    /// <summary>Gets how often somebody has used the old way to change something.</summary>
    internal int Changes { get; private set; }

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => Task.FromResult<ContractInfo[]>([new("melody.services", "1.0", "melody.system", ["change-settings", "read-settings"])]);

    public Task<EarlierSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => Task.FromResult(Settings);

    public Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken)
    {
        Changes++;
        return Task.CompletedTask;
    }
}
