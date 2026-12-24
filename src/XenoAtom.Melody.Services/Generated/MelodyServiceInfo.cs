// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services.Generated;

/// <summary>For generated code: what the source generator knows about a service.</summary>
public abstract class MelodyServiceInfo
{
    private protected MelodyServiceInfo()
    {
    }

    /// <summary>Gets the id of the service.</summary>
    public abstract string Id { get; }

    /// <summary>Gets the contracts that the service offers.</summary>
    public abstract IReadOnlyList<JsonRpcContractInfo> Provides { get; }

    /// <summary>Gets the contracts in the constructor of the service.</summary>
    public virtual IReadOnlyList<UsedContract> Uses => [];

    /// <summary>Gets the conditions that the service can set.</summary>
    public virtual IReadOnlyList<string> Sets => [];

    /// <summary>Gets whether the service has a <see cref="UseStateDirectoryAttribute"/>.</summary>
    public virtual bool HasStateDirectory => false;

    /// <summary>Gets what can be set from outside.</summary>
    public virtual IReadOnlyList<UsedSetting> Settings => [];

    /// <summary>Gets the groups of settings in the constructor of the service.</summary>
    public virtual IReadOnlyList<MelodySettingsInfo> SettingsGroups => [];

    internal abstract object CreateService(ServiceContext context);

    internal abstract bool ServeService(JsonRpcConnection connection, object service, string contract, int version);
}

/// <summary>For generated code: creates a service and connects it with its clients, without reflection.</summary>
/// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
public abstract class MelodyServiceInfo<T> : MelodyServiceInfo where T : class
{
    private static MelodyServiceInfo<T>? s_info;

    /// <summary>Gets the generated code of the service.</summary>
    /// <exception cref="InvalidOperationException">The class has none.</exception>
    public static MelodyServiceInfo<T> Info => s_info ?? Find();

    /// <summary>Tells the generated code of a service. The module of the service calls it when it is loaded.</summary>
    /// <param name="info">The generated code.</param>
    public static void Register(MelodyServiceInfo<T> info)
    {
        ArgumentNullException.ThrowIfNull(info);
        s_info = info;
    }

    /// <summary>Creates the service.</summary>
    /// <param name="context">Its surroundings.</param>
    /// <returns>The service.</returns>
    public abstract T Create(ServiceContext context);

    /// <summary>Offers a contract of the service to a client.</summary>
    /// <param name="connection">The connection of the client. It has not started.</param>
    /// <param name="service">The service.</param>
    /// <param name="contract">The name of the contract.</param>
    /// <param name="version">Its major version.</param>
    /// <returns><see langword="false"/> if the service does not have the contract.</returns>
    public abstract bool Serve(JsonRpcConnection connection, T service, string contract, int version);

    internal sealed override object CreateService(ServiceContext context) => Create(context);

    internal sealed override bool ServeService(JsonRpcConnection connection, object service, string contract, int version) => Serve(connection, (T)service, contract, version);

    private static MelodyServiceInfo<T> Find()
    {
        // The runtime runs the initializer of a module when its code first runs. A test can come here before.
        RuntimeHelpers.RunModuleConstructor(typeof(T).Module.ModuleHandle);
        return s_info ?? throw new InvalidOperationException($"The class {typeof(T)} has no generated code. It needs a [MelodyService], and its project the SDK XenoAtom.Melody.Sdk.");
    }
}

/// <summary>For generated code: a contract in the constructor of a service.</summary>
/// <param name="Contract">The contract.</param>
/// <param name="IsOptional">Whether the parameter can be <see langword="null"/>, when the machine does not have the contract.</param>
public readonly record struct UsedContract(JsonRpcContractInfo Contract, bool IsOptional);

/// <summary>For generated code: a <see cref="UseSettingAttribute"/> of a service.</summary>
/// <param name="Name">The name.</param>
/// <param name="Default">The value when nobody sets one, or <see langword="null"/>.</param>
public readonly record struct UsedSetting(string Name, string? Default);
