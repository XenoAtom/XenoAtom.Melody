// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Immutable;

namespace XenoAtom.Melody.Services.Generators;

/// <summary>What the generated code of a service needs. It compares by value, so that nothing is written again after an edit that changes nothing.</summary>
/// <param name="TypeName">The class, with <c>global::</c>.</param>
/// <param name="InfoName">The name of the generated class.</param>
/// <param name="Id">The id of the service.</param>
/// <param name="Parameters">The parameters of the constructor.</param>
/// <param name="Provides">The contracts that the class implements.</param>
/// <param name="Sets">The conditions.</param>
/// <param name="HasStateDirectory">Whether it has a <c>[UseStateDirectory]</c>.</param>
/// <param name="Settings">What can be set from outside.</param>
/// <param name="Groups">The groups of settings among the parameters.</param>
internal sealed record ServiceModel(
    string TypeName,
    string InfoName,
    string Id,
    ValueList<ParameterModel> Parameters,
    ValueList<ContractModel> Provides,
    ValueList<string> Sets,
    bool HasStateDirectory,
    ValueList<SettingModel> Settings,
    ValueList<GroupModel> Groups);

/// <summary>A parameter of the constructor.</summary>
/// <param name="Kind">What it gets.</param>
/// <param name="TypeName">The interface of a contract or the record of a group of settings, with <c>global::</c>.</param>
internal readonly record struct ParameterModel(ParameterKind Kind, string TypeName);

internal enum ParameterKind
{
    Context,
    Time,
    Client,
    Contract,
    OptionalContract,
    Settings,
}

/// <summary>A contract that a service offers.</summary>
/// <param name="TypeName">The interface, with <c>global::</c>.</param>
/// <param name="Name">The name of the contract.</param>
/// <param name="Version">Its major version.</param>
internal readonly record struct ContractModel(string TypeName, string Name, int Version);

/// <summary>A record with a <c>[MelodySettings]</c>.</summary>
/// <param name="TypeName">The record, with <c>global::</c>.</param>
/// <param name="Name">The name of the group.</param>
/// <param name="JsonName">The JSON context, with <c>global::</c>.</param>
internal readonly record struct GroupModel(string TypeName, string Name, string JsonName);

/// <summary>A <c>[UseSetting]</c>.</summary>
/// <param name="Name">The name.</param>
/// <param name="Default">The default value, or <see langword="null"/>.</param>
internal readonly record struct SettingModel(string Name, string? Default);

/// <summary>A list that compares by its items.</summary>
internal readonly struct ValueList<T>(ImmutableArray<T> items) : IEquatable<ValueList<T>> where T : IEquatable<T>
{
    public ImmutableArray<T> Items => items.IsDefault ? [] : items;

    public bool Equals(ValueList<T> other) => Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => obj is ValueList<T> other && Equals(other);

    public override int GetHashCode()
    {
        int hash = Items.Length;
        foreach (T item in Items) hash = unchecked(hash * 31 + item.GetHashCode());
        return hash;
    }
}
