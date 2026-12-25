// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>What the service finds on its machine.</summary>
/// <param name="Pairing">The keys, or <see langword="null"/> on a machine that is not paired. There is no server without them.</param>
/// <param name="EndPoint">Where the server listens, or <see langword="null"/> for <see cref="DevlinkServer.Port"/> of all addresses.</param>
/// <param name="FrameworkFolder">The shared framework of Melody with which this process runs.</param>
internal sealed record DevlinkSettings(PairingFile? Pairing, IPEndPoint? EndPoint, string FrameworkFolder)
{
    /// <summary>Reads the settings of the machine. A test has a pairing and an address of its own, because a PC has no such descriptor. The check of the keys is the same.</summary>
    internal static Func<ServiceContext, DevlinkSettings> Read { get; set; } = ReadMachine;

    /// <summary>Gets the name of the machine at the start of this process. A test has the one of its pairing, because a PC has a name of its own.</summary>
    internal string MachineName { get; init; } = Environment.MachineName;

    /// <summary>Gets the only version of TLS. A test on macOS changes it, because .NET has no server for TLS 1.3 there.</summary>
    internal SslProtocols Protocol { get; init; } = SslProtocols.Tls13;

    /// <summary>Gets the architecture of the machine. A test changes it.</summary>
    internal string Architecture { get; init; } = SystemImageInfo.CurrentArchitecture;

    /// <summary>Gets what makes a socket of a descriptor of System, for a tunnel. It owns the descriptor.</summary>
    internal Func<OwnedFd, Socket> OpenSocket { get; init; } = static descriptor => new Socket(new SafeSocketHandle(descriptor.Detach(), ownsHandle: true));

    /// <summary>Gets what is told that the server listens.</summary>
    internal Action<DevlinkServer>? OnListening { get; init; }

    /// <summary>Computes the hash of each assembly of the framework.</summary>
    internal DeviceAssembly[] ReadAssemblies() =>
    [
        .. Directory.EnumerateFiles(FrameworkFolder, "*.dll").Order(StringComparer.Ordinal).Select(static path =>
        {
            using FileStream file = File.OpenRead(path);
            return new DeviceAssembly(Path.GetFileName(path), Convert.ToHexStringLower(SHA256.HashData(file)));
        }),
    ];

    private static DevlinkSettings ReadMachine(ServiceContext context)
    {
        using OwnedFd? descriptor = context.TakeDescriptor(PairingFile.DescriptorName);
        return new DevlinkSettings(descriptor is null ? null : ReadPairing(descriptor), null, FindFramework(MelodySharedFrameworkInfo.DefaultFrameworkName));
    }

    private static PairingFile ReadPairing(OwnedFd descriptor)
    {
        byte[] content = new byte[PairingFile.MaxLength];
        int length = 0;
        using (FdLease lease = descriptor.Borrow())
        {
            while (length < content.Length && LinuxIO.Read(lease.Fd, content.AsSpan(length)).ThrowIfError("read the pairing file") is > 0 and int read) length += read;
        }
        if (length == content.Length) throw new InvalidDataException($"{PairingFile.FileName} is larger than {PairingFile.MaxLength} bytes.");
        try
        {
            return PairingFile.Parse(content.AsSpan(0, length));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(content);
        }
    }

    /// <summary>Finds a framework of this process. A deployed generation has the one of Melody in another folder than the image.</summary>
    /// <remarks>.NET lists the file with the dependencies of each framework. The assemblies tell less: a deployed version of this service can bring all of them itself.</remarks>
    internal static string FindFramework(string name)
    {
        string? dependencies = Array.Find(((string?)AppContext.GetData("APP_CONTEXT_DEPS_FILES") ?? string.Empty).Split(';'), path => Path.GetFileName(path) == $"{name}.deps.json");
        return Path.GetDirectoryName(dependencies) ?? throw new InvalidOperationException($"This process does not run with the framework {name}.");
    }
}
