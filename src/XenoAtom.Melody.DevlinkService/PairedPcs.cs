// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// The PCs that the machine lets in: the one of its <see cref="PairingFile"/>, and those that were added later. These are in a file of this service, so the pairing file stays as it is and an
/// older copy of the system can still read it.
/// </summary>
/// <remarks>Every thread can use it. <see cref="Add"/> and <see cref="Remove"/> wait for the disk, so they do not belong on the loop.</remarks>
internal sealed class PairedPcs
{
    /// <summary>The name of the file in the state directory of the service.</summary>
    internal const string FileName = "pcs.json";

    /// <summary>How many PCs there can be.</summary>
    internal const int MaxCount = 16;

    private const int KnownFormat = 1;

    private readonly Lock _gate = new();
    private readonly string _folder, _machineKey;

    // The one of the pairing file is the first. The array itself never changes.
    private volatile PairedPc[] _pcs;

    /// <summary>Reads the PCs. When the file is damaged or of another machine, only the PC of the pairing file gets in.</summary>
    /// <param name="folder">The state directory.</param>
    /// <param name="pairing">The pairing of the machine.</param>
    /// <param name="log">The log of the service.</param>
    internal PairedPcs(string folder, PairingFile pairing, Logger log)
    {
        _folder = folder;
        _machineKey = pairing.GetMachineKeyHash();
        _pcs = [new PairedPc(null, pairing.PcKey)];
        try
        {
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return;
            PcFile file = JsonSerializer.Deserialize(File.ReadAllBytes(path), PcFileJson.Default.PcFile) ?? throw new InvalidDataException("it is empty");
            if (file.Format != KnownFormat) throw new InvalidDataException($"it has the format {file.Format}, and this version of Melody reads the format {KnownFormat}");
            if (file.MachineKey != _machineKey) return; // The machine was paired again, with a new key. Nobody of before gets in.
            var pcs = new List<PairedPc>(_pcs);
            foreach (PairedPc? pc in file.Pcs)
            {
                if (pc is null || !PairingFile.IsValidName(pc.Name) || !PublicKeyHash.IsValid(pc.Key) || pcs.Exists(other => other.Name == pc.Name || other.Key == pc.Key) || pcs.Count == MaxCount) throw new InvalidDataException("one of its PCs is not possible");
                pcs.Add(pc);
            }
            _pcs = [.. pcs];
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            log.Error($"The file {FileName} with the PCs that were added cannot be used, so only the first one gets in: {exception.Message}. 'melody pair add' writes a new one.");
        }
    }

    /// <summary>Gets all PCs, the one of the pairing file first.</summary>
    internal PairedPc[] List() => _pcs;

    /// <summary>Finds a PC.</summary>
    /// <param name="key">The <see cref="PublicKeyHash"/> of the PC.</param>
    internal PairedPc? Find(string key) => Array.Find(_pcs, pc => pc.Key == key);

    /// <summary>Checks the certificate that somebody has shown.</summary>
    internal bool Contains(X509Certificate? certificate)
    {
        try
        {
            return certificate is X509Certificate2 known && Find(PublicKeyHash.Compute(known)) is not null;
        }
        catch (CryptographicException)
        {
            return false; // A certificate with a key that cannot be read.
        }
    }

    /// <summary>Lets another PC in. It gets in with its next connection.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="key">Its <see cref="PublicKeyHash"/>.</param>
    /// <returns><see langword="false"/> when it was already there with this name.</returns>
    /// <exception cref="JsonRpcException">The PC cannot be added.</exception>
    internal bool Add(string name, string key)
    {
        if (!PairingFile.IsValidName(name)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{name}' is not the name of a PC. It has only letters from a to z, digits and hyphens, and starts with a letter.");
        if (!PublicKeyHash.IsValid(key)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The key of the PC is not a SHA-256 of 64 hexadecimal digits in lower case. 'melody pair show' shows it on the other PC.");
        lock (_gate)
        {
            if (Find(key) is { } known)
            {
                if (known.Name == name) return false;
                throw new JsonRpcException(JsonRpcErrorCodes.WrongState, known.Name is null ? "The PC with this key has paired the machine, so it gets in already." : $"The PC with this key gets in already, with the name '{known.Name}'.");
            }
            if (Array.Exists(_pcs, pc => pc.Name == name)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"Another PC has the name '{name}'. Remove it first, or choose another name.");
            if (_pcs.Length == MaxCount) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"{MaxCount} PCs get in, and more are not possible. Remove one first.");
            Write([.. _pcs, new PairedPc(name, key)]);
            return true;
        }
    }

    /// <summary>Lets a PC no longer in. Its connections stay until <see cref="SessionList.Abort"/>.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>The <see cref="PublicKeyHash"/> of the PC.</returns>
    /// <exception cref="JsonRpcException">There is no such PC.</exception>
    internal string Remove(string name)
    {
        lock (_gate)
        {
            PairedPc pc = Array.Find(_pcs, pc => pc.Name is not null && pc.Name == name)
                ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"No PC with the name '{name}' was added to this machine. The PC that has paired it cannot be removed: only a new pairing replaces it.");
            Write([.. _pcs.Where(other => other != pc)]);
            return pc.Key;
        }
    }

    private void Write(PairedPc[] pcs)
    {
        using (var folder = new SecureDirectory(_folder))
        {
            folder.WriteAtomically(FileName, JsonSerializer.SerializeToUtf8Bytes(new PcFile(KnownFormat, _machineKey, pcs[1..]), PcFileJson.Default.PcFile), isPrivate: true);
        }
        _pcs = pcs;
    }
}

/// <summary>The content of <see cref="PairedPcs.FileName"/>.</summary>
/// <param name="Format">The format of the file.</param>
/// <param name="MachineKey">The <see cref="PublicKeyHash"/> of the machine to which the PCs were added.</param>
/// <param name="Pcs">The PCs that were added.</param>
internal sealed record PcFile(int Format, string MachineKey, PairedPc[] Pcs);

/// <summary>The types of <see cref="PairedPcs.FileName"/>. A member that is not known is an error, because it could be a restriction.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PcFile))]
internal sealed partial class PcFileJson : JsonSerializerContext;
