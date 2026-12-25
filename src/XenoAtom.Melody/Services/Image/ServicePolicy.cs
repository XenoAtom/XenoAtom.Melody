// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What each service can get at most: the content of <c>policy.json</c>. <see cref="ServiceRights"/> is what it really gets.</summary>
public sealed record ServicePolicy
{
    /// <summary>The name of the file, beside System.</summary>
    public const string FileName = "policy.json";

    /// <summary>The format that this version of Melody reads and writes.</summary>
    public const int KnownFormat = 2;

    /// <summary>Gets the format of the file.</summary>
    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets one rule for each service, sorted by their id.</summary>
    public required ServiceRule[] Rules { get; init; }

    /// <summary>Gets from whom the machine accepts packages and other images.</summary>
    public ImageTrust Trust { get; init => field = value ?? new(); } = new();

    /// <summary>Reads a <c>policy.json</c>.</summary>
    /// <param name="json">The content of the file.</param>
    /// <returns>The policy.</returns>
    /// <exception cref="InvalidDataException">The file cannot be used. The message tells why.</exception>
    public static ServicePolicy Parse(ReadOnlySpan<byte> json)
    {
        ServicePolicy policy = ImageFile.Read<ServicePolicy>(json, FileName, KnownFormat);
        if (policy.Rules is null || Array.Exists(policy.Rules, static rule => rule is null)) throw new InvalidDataException($"{FileName} is not valid: A value is null.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var users = new HashSet<int>();
        foreach (ServiceRule rule in policy.Rules)
        {
            string? problem = rule.FindProblem() ?? (ids.Add(rule.Id) ? users.Add(rule.Uid) ? null : $"Two rules have the user id {rule.Uid}." : $"The service {rule.Id} has two rules.");
            if (problem is not null) throw new InvalidDataException($"{FileName} is not valid: {problem}");
        }
        if (policy.Trust.FindProblem() is { } wrong) throw new InvalidDataException($"{FileName} is not valid: {wrong}");
        return policy;
    }

    /// <summary>Gets the content of the file.</summary>
    /// <returns>JSON with indentation and a line feed at the end. What is empty is left out.</returns>
    public string ToJson() => ImageFile.Write(this);

    /// <summary>Finds the rule for a service.</summary>
    /// <param name="id">The id of the service.</param>
    /// <returns>The rule, or <see langword="null"/>. A service without a rule does not run.</returns>
    public ServiceRule? Find(string id) => Array.Find(Rules, rule => rule.Id == id);
}

/// <summary>What one service can get at most. The properties are those of <see cref="GrantAttribute"/>.</summary>
public sealed record ServiceRule
{
    /// <summary>The value of <see cref="Signer"/> for a service that is a part of the image.</summary>
    public const string ImageSigner = "image";

    /// <summary>The first and the last id of the user of a service of the image.</summary>
    internal const int FirstUid = 900, LastUid = 999;

    /// <summary>Gets the id of the service.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the id of the user and of the group under which the service runs.</summary>
    public required int Uid { get; init; }

    /// <summary>Gets who vouches for the service. <c>image</c> is the image itself, and an installed package has its <see cref="Packaging.PackageSource">source</see>.</summary>
    public string Signer { get; init => field = value ?? string.Empty; } = ImageSigner;

    /// <summary>Gets the classes of devices, such as <c>input</c> or <c>input:write</c>.</summary>
    public string[] Devices { get; init => field = value ?? []; } = [];

    /// <summary>Gets the privileges of the kernel.</summary>
    public KernelRight[] KernelRights { get; init => field = value ?? []; } = [];

    /// <summary>Gets the programs of the image that the service can start.</summary>
    public string[] Programs { get; init => field = value ?? []; } = [];

    /// <summary>Gets the contracts in all their major versions, such as <c>melody.time</c> or <c>melody.time/set</c>, or <see cref="AllContracts"/>.</summary>
    public string[] Contracts { get; init => field = value ?? []; } = [];

    /// <summary>Gets whether the service can use the network of the machine.</summary>
    public bool Network { get; init; }

    /// <summary>Gets the ports on which the service can listen.</summary>
    public int[] ListenPorts { get; init => field = value ?? []; } = [];

    /// <summary>Gets whether the service gets the texts of the passwords in its settings. Only the <see cref="ImageSigner">image</see> can approve one of its own services.</summary>
    public bool Secrets { get; init; }

    /// <summary>Gets the kinds of scopes that the service can create.</summary>
    public string[] CreateScopes { get; init => field = value ?? []; } = [];

    /// <summary>Gets the limits. In a <see cref="ServicePolicy"/>, all of them have a value.</summary>
    public ResourceLimits Limits { get; init => field = value ?? new(); } = new();

    /// <summary>Gets the limits of a service for which the image says nothing.</summary>
    internal static ResourceLimits DefaultLimits { get; } = new() { MemoryMiB = 96, Processes = 32, CpuPercent = 100, OpenFiles = 512 };

    /// <summary>Finds the first value that is not possible.</summary>
    internal string? FindProblem()
    {
        if (!ServiceName.IsValid(Id)) return $"'{Id}' is not a valid name. It needs {ServiceName.Rule}.";

        // 0 is root, and the others belong to the system or to users. An installed package has a user of its own, or the one of the service of the image that it replaces, whose data it gets.
        bool isPackage = Signer != ImageSigner;
        if (isPackage && !Packaging.PackageSource.IsValid(Signer)) return $"{Id} has the unknown signer '{Signer}'.";
        if (isPackage && Secrets) return $"{Id} comes from '{Signer}' and would get passwords, which only a service of the image can get.";
        if (Uid is < FirstUid or > LastUid && !(isPackage && Uid is >= Packaging.PackageEntry.FirstUser and <= Packaging.PackageEntry.LastUser))
            return isPackage ? $"{Id} has the user id {Uid}. It has to be from {Packaging.PackageEntry.FirstUser} to {Packaging.PackageEntry.LastUser}, or the one of the service of the image that it replaces." : $"{Id} has the user id {Uid}. It has to be from {FirstUid} to {LastUid}.";
        foreach (string contract in Contracts)
        {
            if (contract == AllContracts) continue;
            (string name, string? permission) = Split(contract, PermissionSeparator);
            if (!ServiceName.IsValid(name) || (permission is not null && !ServiceName.IsWord(permission))) return $"{Id} has the contract '{contract}'. It has to be a text such as 'melody.time' or 'melody.time/set'.";
        }
        foreach (string device in Devices)
        {
            (string name, string? access) = Split(device, AccessSeparator);
            if (!ServiceName.IsWord(name) || access is not (null or WriteAccess)) return $"{Id} has the device '{device}'. It has to be a text such as 'input' or 'input{AccessSeparator}{WriteAccess}'.";
        }
        foreach (string program in Programs)
        {
            if (!ServiceName.IsProgram(program)) return $"{Id} has the program '{program}', which is not the name of one. {ServiceName.ProgramRule}.";
        }
        if (Array.Find(CreateScopes, static scope => !ServiceName.IsWord(scope)) is { } wrong) return $"{Id} has the scope '{wrong}', which is not a name.";
        foreach (int port in ListenPorts)
        {
            if (port is < 1 or > 65535) return $"{Id} has the port {port}. A port is a number from 1 to 65535.";
        }
        return Limits.FindProblem();
    }

    /// <summary>In <see cref="Contracts"/>: every contract with every permission. It has no effect outside of a development image.</summary>
    internal const string AllContracts = "*";

    /// <summary>Between a contract and a permission, as everywhere, and between a class of devices and the access.</summary>
    internal const char PermissionSeparator = '/', AccessSeparator = ':';

    /// <summary>The access to devices that can also be written.</summary>
    internal const string WriteAccess = "write";

    /// <summary>Takes a text such as <c>melody.time/set</c> or <c>input:write</c> apart.</summary>
    internal static (string Name, string? Right) Split(string? grant, char separator) =>
        (grant ?? string.Empty).IndexOf(separator) is var index and >= 0 ? (grant![..index], grant[(index + 1)..]) : (grant ?? string.Empty, null);
}
