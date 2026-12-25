// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Firmware;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

/// <summary>The installation of the running system on a new disk, with folders instead of partitions.</summary>
[TestClass]
public sealed class SystemInstallerTests
{
    private const int PartitionSize = 4 << 20;
    private static readonly Guid s_running = Guid.NewGuid();
    private static readonly BootCopy s_current = new('B', BootCopyReason.Default, s_running);
    private static readonly GptPartitionRecord s_newEsp = GptDiskFormatter.CreateSystemPartitions(8L << 30, 256L << 20, 1L << 30, Architecture.X64)![0];
    private static readonly string s_loader = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "EFI/BOOT/BOOTAA64.EFI" : "EFI/BOOT/BOOTX64.EFI";
    private static readonly byte[] s_pairing = Encoding.ASCII.GetBytes("""{ "name": "lab-pc" }""");
    private static readonly byte[] s_settings = Encoding.ASCII.GetBytes("""{ "format": 1, "groups": { "melody.machine": { "name": "kitchen" } } }""");
    private static readonly byte[] s_secrets = Encoding.ASCII.GetBytes("the passwords, which the installer does not read");

    private readonly List<EfiBootEntry> _entries = [];
    private string _root = "";

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("melody-installer-").FullName;
        foreach (string folder in (string[])["stick/melody/a", "stick/melody/b", "stick/EFI/BOOT", "disk"]) Directory.CreateDirectory(Path.Combine(_root, folder));
        File.WriteAllBytes(Path.Combine(_root, "new-os-a"), new byte[PartitionSize]);

        // The stick runs its copy B, after an update.
        byte[] os = new byte[(3 << 20) + 4096], kernel = new byte[(1 << 20) + 100], initramfs = new byte[5000];
        foreach (byte[] content in (byte[][])[os, kernel, initramfs]) Random.Shared.NextBytes(content);
        var image = new SystemImageInfo(1, "1.0", "os-7", SystemImageInfo.CurrentArchitecture, "quiet", SystemImageFile.FromBytes(os), SystemImageFile.FromBytes(kernel), SystemImageFile.FromBytes(initramfs));
        File.WriteAllBytes(Path.Combine(_root, "running-os-b"), [.. os, .. new byte[1000]]);
        Write("stick/melody/b/vmlinuz", kernel);
        Write("stick/melody/b/initramfs.cpio.zst", initramfs);
        Write("stick/melody/b/image.json", image.ToJson());
        Write("stick/melody/b/boot.cfg", SystemDiskLayout.CreateBootConfig('B', "quiet"));
        Write("stick/melody/default", SystemDiskLayout.CreateDefaultFile('B'));
        Write("stick/melody/machine.cfg", "cmdline=melody.log=debug\n"u8.ToArray());
        Write($"stick/{s_loader}", [1, 2, 3]);
        Write("stick/report.txt", [4]);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task The_running_copy_becomes_copy_A_of_the_new_disk()
    {
        Dictionary<string, byte[]> stick = ReadFiles("stick");
        var steps = new List<SystemCopyStep>();
        using (SystemInstaller installer = Open())
        {
            Assert.IsNull(await installer.WriteAsync(s_pairing, s_settings, s_secrets, step =>
            {
                Assert.AreEqual(step == SystemCopyStep.Complete, CanStart(), "The settings of the copy are last.");
                steps.Add(step);
                return Task.CompletedTask;
            }));
        }

        CollectionAssert.AreEqual(Enum.GetValues<SystemCopyStep>(), steps);
        AssertComplete();
        CollectionAssert.AreEquivalent(new[] { s_loader, "melody/default", "melody/machine.cfg", "melody/pairing.json", "melody/settings.json", "melody/secrets.json", "melody/a/boot.cfg", "melody/a/image.json", "melody/a/vmlinuz", "melody/a/initramfs.cpio.zst" }, ReadFiles("disk").Keys.ToArray());
        Assert.IsTrue(Directory.Exists(Path.Combine(_root, "disk/melody/b")), "The first update needs the folder.");
        Assert.AreEqual(new EfiBootEntry("Melody", new EfiPartition(1, 2048, 256 * 2048, s_newEsp.UniqueGuid), @"\" + s_loader.Replace('/', '\\')), _entries.Single());

        // Nothing has changed on the stick.
        foreach ((string name, byte[] content) in ReadFiles("stick")) CollectionAssert.AreEqual(stick[name], content, name);
    }

    [TestMethod]
    public async Task A_power_cut_at_any_moment_leaves_a_disk_that_does_not_start_or_is_complete()
    {
        int stop = 0;
        for (bool isComplete = false; !isComplete; stop++)
        {
            // The disk has what the power cuts before have left.
            int change = 0;
            using (SystemInstaller installer = Open(() =>
            {
                if (change++ == stop) throw new PowerCutException();
            }))
            {
                try
                {
                    await installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null);
                    isComplete = true;
                }
                catch (PowerCutException)
                {
                    // The machine starts again.
                }
            }

            string? problem = SystemInstaller.FindProblem(new EspVolume(Path.Combine(_root, "disk")));
            Assert.AreEqual(CanStart(), problem is not null, "A disk without a system can be used again, and one with a system never.");
            if (!CanStart()) continue;
            AssertComplete();
            Assert.IsNotEmpty(_entries, "Some machines start a disk only when their firmware has its entry, and nobody can install this one again.");
            if (isComplete) break;

            // The power was cut after the last change.
            Assert.Contains("a system of Melody is on it", problem!);
            isComplete = true;
        }
        Assert.IsGreaterThan(15, stop);
    }

    /// <summary>The pairing has a key of the machine, the settings can be private too, the passwords are, and FAT only frees the space of a file that is deleted.</summary>
    [TestMethod]
    [DataRow("pairing.json")]
    [DataRow("settings.json")]
    [DataRow("secrets.json")]
    public async Task A_private_file_that_an_interrupted_installation_has_left_is_overwritten(string name)
    {
        string file = Path.Combine(_root, "disk", "melody", name), space = Path.Combine(_root, "space");
        byte[] content = name switch { "pairing.json" => s_pairing, "settings.json" => s_settings, _ => s_secrets };
        using (SystemInstaller installer = Open(() =>
        {
            if (File.Exists(file)) throw new PowerCutException();
        })) await Assert.ThrowsExactlyAsync<PowerCutException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null));
        CollectionAssert.AreEqual(content, File.ReadAllBytes(file));

        File.CreateHardLink(space, file);
        using (SystemInstaller installer = Open()) await installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null);
        CollectionAssert.AreEqual(new byte[content.Length], File.ReadAllBytes(space));
        AssertComplete();
    }

    /// <summary>Somebody has reset all settings on the stick between two attempts.</summary>
    [TestMethod]
    public async Task Without_settings_those_of_an_earlier_attempt_are_gone()
    {
        string settings = Path.Combine(_root, "disk", "melody", "settings.json"), secrets = Path.Combine(_root, "disk", "melody", "secrets.json");
        using (SystemInstaller installer = Open(() =>
        {
            if (File.Exists(settings) && File.Exists(secrets)) throw new PowerCutException();
        })) await Assert.ThrowsExactlyAsync<PowerCutException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null));
        using (SystemInstaller installer = Open()) await installer.WriteAsync(s_pairing, settings: null, secrets: null, onStep: null);
        Assert.IsTrue(CanStart());
        Assert.IsFalse(File.Exists(settings));
        Assert.IsFalse(File.Exists(secrets));
    }

    [TestMethod]
    [DataRow("running-os-b")]
    [DataRow("stick/melody/b/vmlinuz")]
    [DataRow("stick/melody/b/initramfs.cpio.zst")]
    public async Task A_damaged_stick_gives_no_disk_that_starts(string file)
    {
        byte[] content = File.ReadAllBytes(Path.Combine(_root, file));
        content[1000] ^= 1;
        Write(file, content);
        using SystemInstaller installer = Open();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null));
        Assert.IsFalse(CanStart());
    }

    [TestMethod]
    [DataRow("pairing.json")]
    [DataRow("settings.json")]
    [DataRow("secrets.json")]
    public async Task A_file_that_the_disk_did_not_keep_is_found(string name)
    {
        using SystemInstaller installer = Open();
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, step =>
        {
            if (step == SystemCopyStep.Written) Write($"disk/melody/{name}", new byte[new FileInfo(Path.Combine(_root, "disk/melody", name)).Length]);
            return Task.CompletedTask;
        }));
        Assert.IsFalse(CanStart());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_failed_or_cancelled_installation_erases_all_private_files(bool cancel)
    {
        using SystemInstaller installer = Open();
        using var stop = new CancellationTokenSource();
        Task<string?> installation = installer.WriteAsync(s_pairing, s_settings, s_secrets, step =>
        {
            if (step == SystemCopyStep.Written)
            {
                foreach (string name in new[] { "pairing.json", "settings.json", "secrets.json" })
                    File.CreateHardLink(Path.Combine(_root, name), Path.Combine(_root, "disk", "melody", name));
                if (cancel) stop.Cancel();
                else Write("disk/melody/a/vmlinuz", [0]);
            }
            return Task.CompletedTask;
        }, stop.Token);
        if (cancel) await Assert.ThrowsAsync<OperationCanceledException>(() => installation);
        else await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installation);
        Assert.IsFalse(CanStart());
        foreach (string name in new[] { "pairing.json", "settings.json", "secrets.json" })
        {
            Assert.IsFalse(File.Exists(Path.Combine(_root, "disk", "melody", name)));
            byte[] erased = File.ReadAllBytes(Path.Combine(_root, name));
            CollectionAssert.AreEqual(new byte[erased.Length], erased);
        }
    }

    [TestMethod]
    public async Task A_failure_after_boot_cfg_keeps_the_private_files_for_the_first_start()
    {
        using SystemInstaller installer = Open(() =>
        {
            if (CanStart()) throw new IOException("The last write was not confirmed.");
        });
        await Assert.ThrowsExactlyAsync<IOException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null));
        AssertComplete();
    }

    [TestMethod]
    public async Task Without_a_boot_loader_or_settings_of_the_machine()
    {
        File.Delete(Path.Combine(_root, "stick/melody/machine.cfg"));
        using (SystemInstaller installer = Open()) await installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null);
        Assert.IsFalse(File.Exists(Path.Combine(_root, "disk/melody/machine.cfg")));

        Directory.Delete(Path.Combine(_root, "disk"), recursive: true);
        Directory.CreateDirectory(Path.Combine(_root, "disk"));
        File.Delete(Path.Combine(_root, "stick", s_loader));
        using (SystemInstaller installer = Open(static () => Assert.Fail("Something was written.")))
            Assert.Contains(s_loader, (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null))).Message);
    }

    [TestMethod]
    public async Task A_firmware_that_refuses_the_entry_is_a_warning()
    {
        using SystemInstaller installer = Open(refuses: true);
        Assert.Contains("The firmware has not taken the entry 'Melody'", (await installer.WriteAsync(s_pairing, s_settings, s_secrets, onStep: null))!);
        AssertComplete();
    }

    [TestMethod]
    [DataRow("melody/a/boot.cfg", "a system of Melody is on it")]
    [DataRow("melody/b/boot.cfg", "a system of Melody is on it")]
    [DataRow("letter.txt", "'letter.txt', which is not from Melody")]
    [DataRow("EFI/Microsoft/Boot/bootmgfw.efi", "'EFI/Microsoft', which is not from Melody")]
    [DataRow("EFI/BOOT/grub.cfg", "'EFI/BOOT/grub.cfg', which is not from Melody")]
    [DataRow("melody/b/vmlinuz", "'melody/b/vmlinuz', which is not from Melody")]
    public void A_disk_with_something_on_its_first_partition_is_refused(string file, string reason)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, "disk", file))!);
        Write($"disk/{file}", [0]);
        Assert.Contains(reason, SystemInstaller.FindProblem(new EspVolume(Path.Combine(_root, "disk")))!);
    }

    [TestMethod]
    public void Only_a_disk_that_was_prepared_for_it_is_used()
    {
        GptPartitionRecord[] prepared = CreatePartitions();
        BlockDeviceInfo stick = CreateDisk("/dev/sda", CreatePartitions(s_running)), good = CreateDisk("/dev/nvme0n1", prepared);
        Assert.IsNull(Find(good));

        AssertRefused("There is no disk /dev/sdx", good, target: "/dev/sdx");
        AssertRefused("Melody runs from it", good, target: "/dev/sda");
        AssertRefused("Melody runs from it", CreateDisk("/dev/nvme0n1", stick.Inspection.Partitions));
        AssertRefused("nothing can be written to it", good with { IsReadOnly = true });
        AssertRefused("it was not prepared", CreateDisk("/dev/nvme0n1", [prepared[0], prepared[3] with { PartitionNumber = 2 }]));
        AssertRefused("it was not prepared", CreateDisk("/dev/nvme0n1", prepared[..3]));
        AssertRefused("it was not prepared", CreateDisk("/dev/nvme0n1", [prepared[0] with { Name = "New MelodyEFI" }, .. prepared[1..]]));
        AssertRefused("it was not prepared", good with { Inspection = good.Inspection with { BackupHeaderValid = false } });
        AssertRefused("it was not prepared", good with { Inspection = new GptInspectionResult(DiskPartitionTableKind.Blank, null, [], false, false) });

        // Two names of one disk, or a copy of it.
        Assert.Contains("the same partitions as /dev/sdb", SystemInstaller.FindProblem(s_current, [stick, good, CreateDisk("/dev/sdb", prepared)], "/dev/nvme0n1")!);
        Assert.Contains("The disk that this system was started from is not there", SystemInstaller.FindProblem(s_current, [good], "/dev/nvme0n1")!);

        string? Find(BlockDeviceInfo disk, string target = "/dev/nvme0n1") => SystemInstaller.FindProblem(s_current, [stick, disk], target);

        void AssertRefused(string reason, BlockDeviceInfo disk, string target = "/dev/nvme0n1") => Assert.Contains(reason, Find(disk, target) ?? "");

        static GptPartitionRecord[] CreatePartitions(Guid? esp = null)
        {
            GptPartitionRecord[] partitions = GptDiskFormatter.CreateSystemPartitions(8L << 30, 256L << 20, 1L << 30, Architecture.X64)!;
            if (esp is { } id) partitions[0] = partitions[0] with { UniqueGuid = id };
            return partitions;
        }

        static BlockDeviceInfo CreateDisk(string path, IReadOnlyList<GptPartitionRecord> partitions) =>
            new(Path.GetFileName(path), path, 8L << 30, false, false, "", "", new GptInspectionResult(DiskPartitionTableKind.Gpt, Guid.NewGuid(), partitions, true, true), []);
    }

    /// <summary>A disk can be pulled out after it was checked, and another one gets its name.</summary>
    [TestMethod]
    public void A_disk_that_is_another_one_now_is_not_opened()
    {
        const int Size = 8 << 20;
        string device = Path.Combine(_root, "sdb");
        GptPartitionRecord[] partitions = [s_newEsp with { FirstLba = 2048, LastLba = 4095 }];
        Guid disk = Guid.NewGuid();
        Replace(disk, partitions);
        BlockDeviceInfo found;
        using (FileStream stream = File.OpenRead(device)) found = new BlockDeviceInfo("sdb", device, Size, false, false, "", "", GptDiskFormatter.Inspect(stream, Size), []);

        SystemInstaller.OpenChecked(found).Dispose();
        Replace(Guid.NewGuid(), partitions);
        AssertRefused();
        Replace(disk, [partitions[0] with { UniqueGuid = Guid.NewGuid() }]);
        AssertRefused();
        File.WriteAllBytes(device, new byte[Size / 2]);
        AssertRefused();

        void AssertRefused() => Assert.Contains("it is not the disk anymore that was checked", Assert.ThrowsExactly<InvalidOperationException>(() => SystemInstaller.OpenChecked(found)).Message);

        void Replace(Guid id, GptPartitionRecord[] table)
        {
            using var stream = new FileStream(device, FileMode.Create, FileAccess.ReadWrite);
            stream.SetLength(Size);
            GptDiskFormatter.WriteTable(stream, Size, id, table, areNew: true);
        }
    }

    private SystemInstaller Open(Action? afterChange = null, bool refuses = false)
    {
        var source = new SystemDiskSource(new EspVolume(Path.Combine(_root, "stick")), copy => Path.Combine(_root, $"running-os-{char.ToLowerInvariant(copy)}"), extraArguments: null, 'B');
        return new SystemInstaller(Stream.Null, new EspVolume(Path.Combine(_root, "disk")), s_newEsp, Path.Combine(_root, "new-os-a"), source)
        {
            AfterChange = afterChange,
            StoreEntry = entry =>
            {
                if (refuses) return LinuxError.NoSpaceLeft;
                _entries.Add(entry);
                return LinuxResult<ushort>.Success(3);
            },
        };
    }

    /// <summary>The boot loader finds a copy only with its settings, whatever else is there.</summary>
    private bool CanStart() => File.Exists(Path.Combine(_root, "disk/melody/a/boot.cfg")) || File.Exists(Path.Combine(_root, "disk/melody/b/boot.cfg"));

    private void AssertComplete()
    {
        SystemImageInfo image = SystemImageInfo.Parse(File.ReadAllBytes(Path.Combine(_root, "stick/melody/b/image.json")));
        Assert.AreEqual(image.Os, SystemImageFile.FromBytes(File.ReadAllBytes(Path.Combine(_root, "new-os-a")).AsSpan(0, (int)image.Os.Length)));
        Dictionary<string, byte[]> files = ReadFiles("disk"), stick = ReadFiles("stick");
        foreach (string name in (string[])["vmlinuz", "initramfs.cpio.zst", "image.json"]) CollectionAssert.AreEqual(stick[$"melody/b/{name}"], files[$"melody/a/{name}"], name);
        foreach (string name in (string[])[s_loader, "melody/machine.cfg"]) CollectionAssert.AreEqual(stick[name], files[name], name);
        CollectionAssert.AreEqual(SystemDiskLayout.CreateBootConfig('A', "quiet"), files["melody/a/boot.cfg"]);
        CollectionAssert.AreEqual(SystemDiskLayout.CreateDefaultFile('A'), files["melody/default"]);
        CollectionAssert.AreEqual(s_pairing, files["melody/pairing.json"]);
        CollectionAssert.AreEqual(s_settings, files["melody/settings.json"]);
        CollectionAssert.AreEqual(s_secrets, files["melody/secrets.json"]);
    }

    private Dictionary<string, byte[]> ReadFiles(string folder) =>
        Directory.GetFiles(Path.Combine(_root, folder), "*", SearchOption.AllDirectories).ToDictionary(path => Path.GetRelativePath(Path.Combine(_root, folder), path).Replace('\\', '/'), File.ReadAllBytes);

    private void Write(string file, byte[] content) => File.WriteAllBytes(Path.Combine(_root, file), content);

    private sealed class PowerCutException : Exception;
}
