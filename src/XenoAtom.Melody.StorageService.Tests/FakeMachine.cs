// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>A machine whose disks are in memory. Its programs write only the signature of a file system, where the real ones write it.</summary>
internal sealed class FakeMachine : IDiskMachine
{
    internal const long MiB = 1024 * 1024;

    /// <summary>A small disk that is large enough for Melody.</summary>
    internal const long Size = 140 * MiB;

    private readonly Dictionary<string, FakeDisk> _disks = [];
    private readonly Dictionary<string, DeviceFacts> _facts = [];
    private readonly List<DeviceEntry> _entries = [];
    private uint _minor;

    /// <summary>Gets or sets from where Melody runs. The default is from memory.</summary>
    internal SystemDevice System { get; set; } = new(IsKnown: true, null);

    /// <summary>Gets the programs that ran, with their arguments.</summary>
    internal List<string> Commands { get; } = [];

    /// <summary>Gets the devices that somebody else uses.</summary>
    internal HashSet<string> InUse { get; } = [];

    /// <summary>Gets where the reading of a device fails.</summary>
    internal Dictionary<string, long> BadBytes { get; } = [];

    /// <summary>Gets or sets what happens in the place of a program. Its result is the one of the program.</summary>
    internal Func<string, string[], Task<string?>>? Program { get; set; }

    /// <summary>Gets the devices, as <c>melody.devices</c> gives them.</summary>
    internal DeviceEntry[] Entries => [.. _entries];

    /// <summary>Adds a disk with zeros.</summary>
    internal string AddDisk(string name, long bytes = Size, int sectorSize = 512, bool isReadOnly = false, string? model = "Test disk")
    {
        Add(name, $"/devices/{name}", bytes, sectorSize, isReadOnly, model);
        return $"/dev/{name}";
    }

    /// <summary>Adds a partition that the kernel knows.</summary>
    internal string AddPartition(string disk, string name, long bytes, bool isReadOnly = false)
    {
        Add(name, $"/devices/{disk["/dev/".Length..]}/{name}", bytes, 512, isReadOnly, null);
        return $"/dev/{name}";
    }

    internal void Remove(string path)
    {
        _facts.Remove(path);
        _disks.Remove(path);
        _entries.RemoveAll(entry => $"/dev/{entry.File}" == path);
    }

    /// <summary>Has Melody run from a disk or a partition.</summary>
    internal void RunFrom(string path) => System = new SystemDevice(IsKnown: true, _facts[path].Number);

    /// <summary>Changes what the kernel says of a device.</summary>
    internal void Change(string path, Func<DeviceFacts, DeviceFacts> change) => _facts[path] = change(_facts[path]);

    internal void Write(string path, long offset, params ReadOnlySpan<byte> bytes)
    {
        using Stream stream = _disks[path].Open(long.MaxValue);
        stream.Position = offset;
        stream.Write(bytes);
    }

    /// <summary>Changes one byte of a device, whatever its value is.</summary>
    internal void Damage(string path, long offset)
    {
        using Stream stream = _disks[path].Open(long.MaxValue);
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)~value);
    }

    internal GptInspectionResult ReadTable(string path)
    {
        using Stream stream = _disks[path].Open(long.MaxValue);
        return GptDiskFormatter.Inspect(stream, stream.Length);
    }

    /// <summary>Gets a text that changes with each byte of a device.</summary>
    internal string GetHash(string path) => _disks[path].GetHash();

    internal DiskList ReadDisks() => DiskList.Read(Entries, this, static failure => Assert.Fail(failure));

    public SystemDevice GetSystemDevice() => System;

    public DeviceFacts GetFacts(string path) => _facts.TryGetValue(path, out DeviceFacts? facts) ? facts : throw new IOException($"{path} is gone");

    public Stream OpenToRead(string path) => _disks.TryGetValue(path, out FakeDisk? disk) ? disk.Open(BadBytes.GetValueOrDefault(path, long.MaxValue)) : throw new IOException($"{path} is gone");

    public Stream OpenAlone(string path) => InUse.Contains(path) ? throw new DiskInUseException(path) : OpenToRead(path);

    public async Task<string?> RunAsync(string program, string[] arguments)
    {
        lock (Commands) Commands.Add($"{program} {string.Join(' ', arguments)}");
        if (Program is { } replacement && await replacement(program, arguments) is { } failure) return failure;

        // The offset is in sectors for one of them, and in bytes for the other.
        long offset;
        if (program == "mkfs.fat")
        {
            offset = 512 * long.Parse(arguments[Array.IndexOf(arguments, "--offset") + 1], CultureInfo.InvariantCulture);
            Write(arguments[^2], offset + 0x52, "FAT32   "u8);
            Write(arguments[^2], offset + 510, 0x55, 0xAA);
        }
        else
        {
            offset = long.Parse(arguments[Array.IndexOf(arguments, "-E") + 1].Split('=', ',')[1], CultureInfo.InvariantCulture);
            Write(arguments[^2], offset + 1024 + 0x38, 0x53, 0xEF);
        }
        return null;
    }

    private void Add(string name, string path, long bytes, int sectorSize, bool isReadOnly, string? model)
    {
        _entries.Add(new DeviceEntry(path, "block", model, null, null, name));
        _facts.Add($"/dev/{name}", new DeviceFacts(new DeviceNumber(8, _minor++), bytes, sectorSize, isReadOnly));
        _disks.Add($"/dev/{name}", new FakeDisk(bytes));
    }
}
