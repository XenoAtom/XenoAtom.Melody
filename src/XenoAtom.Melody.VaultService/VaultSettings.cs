// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.VaultService;

/// <summary>What the vault opens, and where it is.</summary>
[MelodySettings("test.vault", SettingRisk.None, Json = typeof(VaultSettingsJson))]
internal sealed record VaultSettings
{
    /// <summary>The name of the account.</summary>
    [StringLength(40)]
    public string Account { get; init; } = "";

    /// <summary>The password of the account.</summary>
    [BelongsTo(nameof(Account))]
    public Secret? Password { get; init; }

    /// <summary>The networks that the vault knows.</summary>
    [MaxCount(4)]
    public Dictionary<string, VaultNetwork> Networks { get; init; } = [];

    /// <summary>Where the vault is. It can change this itself.</summary>
    [StringLength(40)]
    public string Place { get; init; } = "";
}

/// <summary>A network that the vault knows.</summary>
internal sealed record VaultNetwork
{
    /// <summary>The name that the network sends.</summary>
    [StringLength(32, MinimumLength = 1)]
    public required string Ssid { get; init; }

    /// <summary>The password of the network.</summary>
    [StringLength(63, MinimumLength = 8), BelongsTo(nameof(Ssid))]
    public Secret? Password { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(VaultSettings))]
internal sealed partial class VaultSettingsJson : JsonSerializerContext;
