// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Globalization;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>A machine whose disks are in memory. Its programs write only the parts of a file system that show that it is there, where the real ones write them.</summary>
internal sealed class FakeMachine : IDiskMachine
{
    internal const long MiB = 1024 * 1024;

    /// <summary>A small disk that is large enough for Melody.</summary>
    internal const long Size = 140 * MiB;

    private readonly Dictionary<string, Device> _devices = [];
    private readonly List<DeviceEntry> _entries = [];
    private uint _minor;

    /// <param name="Offset">Where it begins on the disk. A partition shares the content of its disk.</param>
    private sealed record Device(FakeDisk Disk, long Offset, DeviceFacts Facts)
    {
        internal Stream Open(long badByte = long.MaxValue) => Disk.Open(Offset, Size, badByte);

        internal long Size { get; init; } = Facts.Bytes;
    }

    /// <summary>Gets or sets from where Melody runs. The default is from memory.</summary>
    internal SystemDevice System { get; set; } = new(IsKnown: true, null);

    /// <summary>Gets the programs that ran, with their arguments.</summary>
    internal List<string> Commands { get; } = [];

    /// <summary>Gets the devices that somebody else uses.</summary>
    internal HashSet<string> InUse { get; } = [];

    /// <summary>Gets where the reading of a device fails.</summary>
    internal Dictionary<string, long> BadBytes { get; } = [];

    /// <summary>Gets or sets what happens in the place of a program, or before it. A text is the failure of the program.</summary>
    internal Func<string, string[], Task<string?>>? Program { get; set; }

    /// <summary>Gets or sets what happens before a device is opened for one user alone.</summary>
    internal Action? BeforeOpenAlone { get; set; }

    /// <summary>Gets the devices, as <c>melody.devices</c> gives them.</summary>
    internal DeviceEntry[] Entries => [.. _entries];

    /// <summary>Adds a disk with zeros.</summary>
    internal string AddDisk(string name, long bytes = Size, int sectorSize = 512, bool isReadOnly = false, string? model = "Test disk", string? serial = null) =>
        Add(name, $"/devices/{name}", new FakeDisk(), 0, bytes, sectorSize, isReadOnly, model, serial);

    /// <summary>Adds a partition that the kernel knows.</summary>
    internal string AddPartition(string disk, string name, long offset, long bytes) => Add(name, $"/devices/{disk["/dev/".Length..]}/{name}", _devices[disk].Disk, offset, bytes, 512, false, null);

    /// <summary>Adds another name of a disk, as the kernel does it for each cable to it.</summary>
    internal string AddSecondName(string disk, string name) => Add(name, $"/devices/{name}", _devices[disk].Disk, 0, _devices[disk].Facts.Bytes, 512, false, null);

    internal void Remove(string path)
    {
        _devices.Remove(path);
        _entries.RemoveAll(entry => $"/dev/{entry.File}" == path);
    }

    /// <summary>Pulls out a disk, and connects another one that gets its name.</summary>
    internal void Exchange(string path, long bytes = Size)
    {
        Remove(path);
        AddDisk(path["/dev/".Length..], bytes);
    }

    /// <summary>Has Melody run from a disk or a partition.</summary>
    internal void RunFrom(string path) => System = new SystemDevice(IsKnown: true, _devices[path].Facts.Number);

    /// <summary>Changes what the kernel says of a device, but not the device.</summary>
    internal void Change(string path, Func<DeviceFacts, DeviceFacts> change) => _devices[path] = _devices[path] with { Facts = change(_devices[path].Facts) };

    internal void Write(string path, long offset, params ReadOnlySpan<byte> bytes)
    {
        using Stream stream = _devices[path].Open();
        stream.Position = offset;
        stream.Write(bytes);
    }

    /// <summary>Changes one byte of a device, whatever its value is.</summary>
    internal void Damage(string path, long offset)
    {
        using Stream stream = _devices[path].Open();
        stream.Position = offset;
        int value = stream.ReadByte();
        stream.Position = offset;
        stream.WriteByte((byte)~value);
    }

    internal GptInspectionResult ReadTable(string path)
    {
        using Stream stream = _devices[path].Open();
        return GptDiskFormatter.Inspect(stream, stream.Length);
    }

    /// <summary>Gets a text that changes with each byte of the disk of a device.</summary>
    internal string GetHash(string path) => _devices[path].Disk.GetHash();

    internal DiskList ReadDisks() => DiskList.Read(Entries, this, static failure => Assert.Fail(failure));

    public SystemDevice GetSystemDevice() => System;

    public OpenedDevice OpenToRead(string path) => _devices.TryGetValue(path, out Device? device) ? new OpenedDevice(device.Open(BadBytes.GetValueOrDefault(path, long.MaxValue)), device.Facts) : throw new IOException($"{path} is gone");

    public OpenedDevice OpenAlone(string path)
    {
        BeforeOpenAlone?.Invoke();
        return InUse.Contains(path) ? throw new DiskInUseException(path) : OpenToRead(path);
    }

    public async Task<string?> RunAsync(string program, string[] arguments)
    {
        lock (Commands) Commands.Add($"{program} {string.Join(' ', arguments)}");
        if (Program is { } replacement && await replacement(program, arguments) is { } failure) return failure;

        // The offset is in sectors for one of them, and in bytes for the other.
        if (program == "mkfs.fat") WriteFat(arguments[^2], 512 * long.Parse(arguments[Array.IndexOf(arguments, "--offset") + 1], CultureInfo.InvariantCulture));
        else Write(arguments[^2], long.Parse(arguments[Array.IndexOf(arguments, "-E") + 1].Split('=', ',')[1], CultureInfo.InvariantCulture) + 1024 + 0x38, 0x53, 0xEF);
        return null;
    }

    /// <summary>Writes what <c>mkfs.fat</c> writes.</summary>
    /// <param name="missing">Which of its four parts is not on the disk, because the power was cut. The disk can write them in any order.</param>
    internal void WriteFat(string path, long offset, int missing = -1)
    {
        const int Reserved = 32, TableSectors = 1000;
        byte[] first = new byte[512], table = [0xF8, 0xFF, 0xFF, 0x0F];
        BinaryPrimitives.WriteUInt16LittleEndian(first.AsSpan(14), Reserved);
        BinaryPrimitives.WriteUInt32LittleEndian(first.AsSpan(36), TableSectors);
        "FAT32   "u8.CopyTo(first.AsSpan(0x52));
        if (missing != 0) Write(path, offset, first);
        if (missing != 1) Write(path, offset + (512 * Reserved), table);
        if (missing != 2) Write(path, offset + (512 * (Reserved + TableSectors)), table);
        if (missing != 3) Write(path, offset + (512 * (Reserved + (2 * TableSectors))), "MELODYEFI  "u8);
    }

    private string Add(string name, string path, FakeDisk disk, long offset, long bytes, int sectorSize, bool isReadOnly, string? model, string? serial = null)
    {
        _entries.Add(new DeviceEntry(path, "block", model, null, null, name) { Serial = serial });
        _devices.Add($"/dev/{name}", new Device(disk, offset, new DeviceFacts(new DeviceNumber(8, _minor++), bytes, offset / 512, sectorSize, isReadOnly)));
        return $"/dev/{name}";
    }
}
