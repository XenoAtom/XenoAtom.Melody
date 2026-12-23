// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

/// <summary>
/// The two copies of the system on a disk, with folders instead of its partitions.
/// </summary>
[TestClass]
public sealed class SystemCopiesTests
{
    private static readonly Guid Esp = new("01020304-0506-0708-090a-0b0c0d0e0f10");
    private readonly List<string> _events = [];
    private string _root = "";

    private string Trial => Path.Combine(_root, "trial");

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("melody-system-copies-").FullName;
        foreach (string folder in (string[])["esp/melody/a", "esp/melody/b", "trial", "image/gen-os-1"]) Directory.CreateDirectory(Path.Combine(_root, folder));
        foreach (string partition in (string[])["os-a", "os-b"]) File.WriteAllBytes(Path.Combine(_root, partition), new byte[PartitionSize]);
        WriteCopy('A', "os-1");
        File.WriteAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile), SystemDiskLayout.CreateDefaultFile('A'));
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Describes_both_copies()
    {
        using (SystemCopies copies = Open('A'))
        {
            Assert.AreEqual('A', copies.Default);
            Assert.AreEqual(new SystemCopy('B', Path.Combine(_root, "os-b"), CanStart: false, Image: null), copies.Other);
            Assert.AreEqual("os-1", copies.Current.Image?.Generation);
            Assert.IsTrue(copies.Current.CanStart);
        }

        WriteCopy('B', "os-2");
        File.WriteAllText(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile), "wrong");
        using (SystemCopies copies = Open('B'))
        {
            Assert.AreEqual('A', copies.Default, "The boot loader starts A when the file is wrong.");
            Assert.AreEqual("os-2", copies.Current.Image?.Generation);
            Assert.AreEqual("os-1", copies.Other.Image?.Generation);
        }
    }

    [TestMethod]
    public void A_copy_that_works_becomes_the_default()
    {
        WriteCopy('B', "os-2");
        new SystemTrial('B', "os-2", DateTimeOffset.UnixEpoch).Save(Trial);
        using (SystemCopies copies = Open('B'))
        {
            copies.ConfirmCurrent();
            Assert.AreEqual('B', copies.Default);
        }

        byte[] content = File.ReadAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile));
        Assert.HasCount(SystemDiskLayout.DefaultFileSize, content);
        Assert.AreEqual((byte)'B', content[0]);
        Assert.IsNull(SystemTrial.Load(Trial));
        Assert.IsEmpty(Directory.GetFiles(Trial));
    }

    [TestMethod]
    public void An_oversized_default_file_means_A_as_in_the_boot_loader()
    {
        string path = Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile);
        var content = new byte[16 * 1024 + 1]; // Greater than MAX_CONFIG_BYTES in melody_boot.c.
        content[0] = (byte)'B';
        File.WriteAllBytes(path, content);

        using SystemCopies copies = Open('B');
        Assert.AreEqual('A', copies.Default, "The boot loader refuses this file, regardless of its first letter.");

        copies.ConfirmCurrent();
        CollectionAssert.AreEqual(SystemDiskLayout.CreateDefaultFile('B'), File.ReadAllBytes(path));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("A file that is longer than one sector.")]
    public void The_file_with_the_default_copy_gets_its_size_back(string content)
    {
        string path = Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile);
        File.WriteAllText(path, content.PadRight(content.Length == 0 ? 0 : 1000));
        using (SystemCopies copies = Open('B')) copies.ConfirmCurrent();
        CollectionAssert.AreEqual(SystemDiskLayout.CreateDefaultFile('B'), File.ReadAllBytes(path));
    }

    [TestMethod]
    [DataRow("", false)]
    [DataRow("\0\0\0\0", false)]
    [DataRow("kernel=/k\r\n# A comment\r\n\tinitrd = /i\r\ncmdline = quiet", true)]
    public void A_copy_without_readable_settings_does_not_exist(string settings, bool canStart)
    {
        WriteCopy('B', "os-2");
        File.WriteAllText(GetPath('B', SystemDiskLayout.BootConfigFileName), settings);
        using SystemCopies copies = Open('A');
        Assert.AreEqual(canStart, copies.Other.CanStart);
        if (!canStart) Assert.ThrowsExactly<InvalidOperationException>(() => copies.StartOtherOnce(waitForPc: false));
    }

    [TestMethod]
    public void The_order_is_stored_after_its_trial()
    {
        WriteCopy('B', "os-2");
        using (SystemCopies copies = Open('A')) copies.StartOtherOnce(waitForPc: true);

        CollectionAssert.AreEqual(new[] { $"order B on {Esp}, trial of B" }, _events);
        Assert.AreEqual("os-2", SystemTrial.Load(Trial)?.Generation);
        Assert.AreEqual((false, true), (SystemTrial.Load(Trial)!.Failed, SystemTrial.Load(Trial)!.WaitForPc));
        Assert.AreEqual((byte)'A', File.ReadAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile))[0]);
    }

    [TestMethod]
    public void Nothing_changes_when_the_firmware_refuses_the_order()
    {
        WriteCopy('B', "os-2");
        using SystemCopies copies = Open('A', static (_, _) => throw new LinuxException(LinuxError.IOError, "order"));
        Assert.ThrowsExactly<LinuxException>(() => copies.StartOtherOnce(waitForPc: false));
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    [TestMethod]
    public void Only_a_complete_copy_that_is_not_the_default_one_is_tried()
    {
        using (SystemCopies copies = Open('A')) Assert.ThrowsExactly<InvalidOperationException>(() => copies.StartOtherOnce(waitForPc: false));

        // B runs once, so A already starts after any reset. An order for A would be no trial.
        WriteCopy('B', "os-2");
        using (SystemCopies copies = Open('B')) Assert.ThrowsExactly<InvalidOperationException>(() => copies.StartOtherOnce(waitForPc: false));
        Assert.IsEmpty(_events);
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    [TestMethod]
    public void The_order_has_the_layout_that_the_boot_loader_reads()
    {
        byte[] order = SystemDiskLayout.CreateBootOnce('B', Esp);

        // The letter, then the GUID as it is in the partition table and in a device path: its first three parts are little-endian.
        Assert.AreEqual("42" + "04030201" + "0605" + "0807" + "090a0b0c0d0e0f10", Convert.ToHexStringLower(order));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SystemDiskLayout.CreateBootOnce('C', Esp));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("""{"copy":"C","time":"2026-12-23T10:00:00+00:00"}""")]
    [DataRow("""{"copy":"AB","time":"2026-12-23T10:00:00+00:00"}""")]
    public void A_damaged_trial_is_no_trial(string content)
    {
        File.WriteAllText(Path.Combine(Trial, SystemTrial.FileName), content);
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    [TestMethod]
    public async Task An_update_replaces_the_other_copy()
    {
        var steps = new List<SystemCopyStep>();
        using (SystemCopies copies = Open('A'))
        {
            await copies.WriteOtherAsync(new TestImage("os-2"), step => { steps.Add(step); return Task.CompletedTask; });
            Assert.IsTrue(copies.Other.CanStart);
            Assert.AreEqual("os-2", copies.Other.Image?.Generation);
            copies.StartOtherOnce(waitForPc: false);
        }

        CollectionAssert.AreEqual(Enum.GetValues<SystemCopyStep>(), steps);
        AssertComplete('B', "os-2");
        CollectionAssert.AreEquivalent(
            new[] { "boot.cfg", "image.json", "initramfs.cpio.zst", "vmlinuz" },
            Directory.GetFiles(GetPath('B', "")).Select(Path.GetFileName).ToArray());

        // Only the order starts it, and only once.
        Assert.AreEqual('A', StartLikeTheBootLoader());
        Assert.AreEqual('B', StartLikeTheBootLoader(order: 'B'));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task A_power_cut_at_any_moment_leaves_a_copy_that_starts(bool afterAnother)
    {
        int stop = 0;
        for (bool complete = false; !complete; stop++)
        {
            // Either the version before is complete, or the disk has what the last power cut has left.
            if (!afterAnother) WriteCopy('B', "os-0");
            int change = 0;
            string settings = GetPath('B', SystemDiskLayout.BootConfigFileName);
            byte[]? before = File.Exists(settings) ? File.ReadAllBytes(settings) : null;
            using (SystemCopies copies = Open('A', afterChange: () =>
            {
                if (change++ == stop)
                {
                    // FAT removes the name of a file and frees its space separately. So the settings can still be there, in space that the
                    // next update gives to another file. A copy that starts with them could lose them.
                    if (before is not null && !File.Exists(settings)) File.WriteAllBytes(settings, before);
                    throw new PowerCutException();
                }

                before = File.Exists(settings) ? File.ReadAllBytes(settings) : null;
            }))
            {
                try
                {
                    await copies.WriteOtherAsync(new TestImage("os-2"), onStep: null);
                    complete = true;
                }
                catch (PowerCutException)
                {
                    // The machine starts again.
                }
            }

            Assert.AreEqual('A', StartLikeTheBootLoader(), $"Stop {stop}");
            AssertComplete('A', "os-1");

            // An order that was left over starts a complete copy too.
            if (StartLikeTheBootLoader(order: 'B') == 'B') AssertComplete('B', "os-2");
            else Assert.IsFalse(complete);
        }

        Assert.IsGreaterThan(12, stop);
    }

    [TestMethod]
    [DataRow("os", false)]
    [DataRow("kernel", false)]
    [DataRow("initramfs", false)]
    [DataRow("os", true)]
    [DataRow("kernel", true)]
    [DataRow("initramfs", true)]
    public async Task A_damaged_version_never_starts(string part, bool isShort)
    {
        WriteCopy('B', "os-0");
        using SystemCopies copies = Open('A');
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => copies.WriteOtherAsync(new TestImage("os-2") { Damaged = part, IsShort = isShort }, onStep: null));

        Assert.IsFalse(copies.Other.CanStart);
        Assert.ThrowsExactly<InvalidOperationException>(() => copies.StartOtherOnce(waitForPc: false));
        Assert.AreEqual('A', StartLikeTheBootLoader(order: 'B'));
    }

    [TestMethod]
    [DataRow("architecture")]
    [DataRow("size")]
    [DataRow("sum of the sizes")]
    [DataRow("command line")]
    public async Task Nothing_changes_when_a_version_does_not_fit(string problem)
    {
        WriteCopy('B', "os-0");
        var image = new TestImage("os-2");
        if (problem == "architecture") image.Image = image.Image with { Architecture = image.Image.Architecture == "x64" ? "arm64" : "x64" };
        if (problem == "size") image.Image = image.Image with { Os = image.Image.Os with { Length = PartitionSize + 1 } };
        if (problem == "sum of the sizes") image.Image = image.Image with { Kernel = image.Image.Kernel with { Length = long.MaxValue }, Initramfs = image.Image.Initramfs with { Length = long.MaxValue } };
        if (problem == "command line") image.Image = image.Image with { CommandLine = "quiet\nkernel=/other" };

        using (SystemCopies copies = Open('A', afterChange: () => Assert.Fail("Something was written.")))
        {
            Exception exception = await Assert.ThrowsAsync<Exception>(() => copies.WriteOtherAsync(image, onStep: null));
            Assert.IsTrue(exception is InvalidDataException or ArgumentException, exception.ToString());
            if (problem == "architecture") Assert.AreEqual($"This version of the system is for {image.Image.Architecture}, and this machine is {SystemImageInfo.CurrentArchitecture}.", exception.Message);
        }

        AssertComplete('B', "os-0");
        Assert.AreEqual('B', StartLikeTheBootLoader(order: 'B'));
    }

    [TestMethod]
    public async Task A_copy_that_is_not_the_default_one_replaces_nothing()
    {
        // B is on trial, so the machine still needs A.
        WriteCopy('B', "os-2");
        using (SystemCopies copies = Open('B'))
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => copies.WriteOtherAsync(new TestImage("os-3"), onStep: null));
        AssertComplete('A', "os-1");
    }

    [TestMethod]
    public async Task An_update_refuses_when_two_disks_have_the_same_identity()
    {
        WriteCopy('B', "os-0");
        BlockDeviceInfo own = CreateDisk("/dev/vda", Esp), clone = CreateDisk("/dev/vdb", Esp), other = CreateDisk("/dev/vdc", Guid.NewGuid());
        using (SystemCopies copies = Open('A', afterChange: () => Assert.Fail("Something was written."), disks: [own, clone, other]))
        {
            var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => copies.WriteOtherAsync(new TestImage("os-2"), onStep: null));
            Assert.Contains("/dev/vda, /dev/vdb", exception.Message);
        }

        AssertComplete('B', "os-0");
        using (SystemCopies copies = Open('A', disks: [own, other])) await copies.WriteOtherAsync(new TestImage("os-2"), onStep: null);
        AssertComplete('B', "os-2");

        static BlockDeviceInfo CreateDisk(string path, Guid esp) => new(Path.GetFileName(path), path, 1L << 30, false, false, "", "",
            new GptInspectionResult(DiskPartitionTableKind.Gpt, Guid.NewGuid(), [new(1, GptDiskFormatter.EfiSystemPartitionTypeGuid, esp, 2048, 4095, 0, SystemDiskLayout.EspPartitionName)], true, true), []);
    }

    [TestMethod]
    public async Task An_image_that_is_written_again_gets_all_its_attempts()
    {
        // It failed as the default copy, and somebody went back to A.
        string image = Path.Combine(_root, "image-2");
        Directory.CreateDirectory(Path.Combine(image, "gen-os-2"));
        var ofB = new GenerationStore(Trial);
        ofB.UseImage(image);
        for (int i = 0; i < ofB.MaxAttempts; i++) ofB.RecordLaunchFailure("os-2", "crashed");
        Assert.IsTrue(ofB.SelectGenerationToLaunch().EnterRecovery);
        GenerationStore ofA = OpenGenerations();
        ofA.RecordLaunchFailure("os-1", "crashed");

        using (SystemCopies copies = Open('A')) await copies.WriteOtherAsync(new TestImage("os-2"), onStep: null);

        Assert.IsFalse(ofB.SelectGenerationToLaunch().EnterRecovery);
        Assert.AreEqual(1, ofA.LoadBootRecord(out _).ConfirmedFailures, "The image that runs keeps its record.");
    }

    [TestMethod]
    public void The_default_copy_of_another_disk_is_a_source()
    {
        WriteCopy('B', "os-2");
        File.WriteAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile), SystemDiskLayout.CreateDefaultFile('B'));
        using (SystemDiskSource source = OpenSource("melody.recovery=1"))
        {
            Assert.AreEqual("os-2", source.Image.Generation);
            Assert.AreEqual("quiet of-os-2 melody.recovery=1", source.Image.CommandLine);
            using Stream os = source.OpenOs(), kernel = source.OpenKernel(), initramfs = source.OpenInitramfs();
            Assert.AreEqual(source.Image.Kernel, SystemImageFile.FromStream(kernel));
            Assert.AreEqual(source.Image.Initramfs, SystemImageFile.FromStream(initramfs));
            Assert.AreEqual(PartitionSize, os.Length);
        }

        using (SystemDiskSource source = OpenSource(null)) Assert.AreEqual("quiet of-os-2", source.Image.CommandLine);
        File.WriteAllText(GetPath('B', SystemDiskLayout.ImageInfoFileName), "{");
        Assert.ThrowsExactly<InvalidDataException>(() => OpenSource(null));

        SystemDiskSource OpenSource(string? extraArguments) => new(new EspVolume(Path.Combine(_root, "esp")), GetOsPath, extraArguments);
    }

    [TestMethod]
    public async Task Three_open_files_are_a_source()
    {
        // The other process has read them to their end, and they are longer than image.json says.
        using SystemFileSource source = OpenFiles(new TestImage("os-2"), atEnd: true, static content => [.. content, 1, 2, 3]);
        using SystemCopies copies = Open('A');
        await copies.WriteOtherAsync(source, onStep: null);
        AssertComplete('B', "os-2");

        // It can be used again, because the files are still open.
        await copies.WriteOtherAsync(source, onStep: null);
        AssertComplete('B', "os-2");
    }

    [TestMethod]
    [DataRow("os", "shorter")]
    [DataRow("kernel", "shorter")]
    [DataRow("initramfs", "shorter")]
    [DataRow("os", "changed")]
    [DataRow("kernel", "changed")]
    [DataRow("initramfs", "changed")]
    public async Task An_open_file_that_changes_during_the_update_never_starts(string name, string change)
    {
        WriteCopy('B', "os-0");
        using SystemFileSource source = OpenFiles(new TestImage("os-2"));
        using SystemCopies copies = Open('A');
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => copies.WriteOtherAsync(source, step =>
        {
            // The other process does it after all checks that come before the first change of the disk.
            if (step != SystemCopyStep.Checked) return Task.CompletedTask;
            using var file = new FileStream(Path.Combine(_root, "sent-" + name), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (change == "shorter") file.SetLength(file.Length / 2);
            else
            {
                int first = file.ReadByte();
                file.Position = 0;
                file.WriteByte((byte)~first);
            }

            return Task.CompletedTask;
        }));

        Assert.IsFalse(copies.Other.CanStart);
        Assert.AreEqual('A', StartLikeTheBootLoader(order: 'B'));
    }

    [TestMethod]
    public void A_pipe_is_no_source()
    {
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In);
        using var handle = new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(), ownsHandle: false);
        using SystemFileSource files = OpenFiles(new TestImage("os-2"));
        using SafeFileHandle file = File.OpenHandle(Path.Combine(_root, "sent-os"), share: FileShare.ReadWrite);
        Assert.AreEqual("initramfs", Assert.ThrowsExactly<ArgumentException>(() => new SystemFileSource(files.Image, file, file, handle)).ParamName);
        Assert.IsFalse(file.IsClosed, "The caller still has it.");
    }

    private SystemFileSource OpenFiles(TestImage image, bool atEnd = false, Func<byte[], byte[]>? change = null)
    {
        return new SystemFileSource(image.Image, OpenFile("os", image.OpenOs()), OpenFile("kernel", image.OpenKernel()), OpenFile("initramfs", image.OpenInitramfs()));

        SafeFileHandle OpenFile(string name, Stream content)
        {
            string path = Path.Combine(_root, "sent-" + name);
            byte[] bytes = ((MemoryStream)content).ToArray();
            File.WriteAllBytes(path, change?.Invoke(bytes) ?? bytes);
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (atEnd) file.Position = file.Length;
            return file.SafeFileHandle; // Moves the position of the descriptor too
        }
    }

    private const int PartitionSize = 4 << 20;

    private SystemCopies Open(char current, Action<char, Guid>? writeOrder = null, Action? afterChange = null, IReadOnlyList<BlockDeviceInfo>? disks = null) =>
        new(new EspVolume(Path.Combine(_root, "esp")), new BootCopy(current, BootCopyReason.Default, Esp), GetOsPath, OpenGenerations())
        {
            WriteOrder = writeOrder ?? ((copy, esp) => _events.Add($"order {copy} on {esp}, trial of {SystemTrial.Load(Trial)?.Copy}")),
            AfterChange = afterChange,
            SameDisks = SystemCopies.FindSameDisks(disks ?? [], Esp),
        };

    private GenerationStore OpenGenerations()
    {
        var generations = new GenerationStore(Trial);
        generations.UseImage(Path.Combine(_root, "image"));
        return generations;
    }

    private string GetOsPath(char copy) => Path.Combine(_root, $"os-{char.ToLowerInvariant(copy)}");

    private string GetPath(char copy, string name) => Path.Combine(_root, "esp", SystemDiskLayout.GetCopyFolder(copy), name);

    private void WriteCopy(char copy, string generation)
    {
        var image = new TestImage(generation);
        Directory.CreateDirectory(GetPath(copy, ""));
        using (var partition = File.OpenWrite(GetOsPath(copy))) image.OpenOs().CopyTo(partition);
        using (var kernel = File.Create(GetPath(copy, SystemDiskLayout.KernelFileName))) image.OpenKernel().CopyTo(kernel);
        using (var initramfs = File.Create(GetPath(copy, SystemDiskLayout.InitramfsFileName))) image.OpenInitramfs().CopyTo(initramfs);
        File.WriteAllBytes(GetPath(copy, SystemDiskLayout.ImageInfoFileName), image.Image.ToJson());
        File.WriteAllBytes(GetPath(copy, SystemDiskLayout.BootConfigFileName), SystemDiskLayout.CreateBootConfig(copy, image.Image.CommandLine));
    }

    // The rules of melody_boot.c: the ordered copy, the default one, then the other one. It takes the first one that has valid settings
    // and all its files.
    private char StartLikeTheBootLoader(char? order = null)
    {
        char first = File.ReadAllText(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile))[0];
        foreach (char copy in new[] { order ?? first, first, SystemDiskLayout.GetOtherCopy(first) })
        {
            string settings = GetPath(copy, SystemDiskLayout.BootConfigFileName);
            if (File.Exists(settings) && File.ReadAllText(settings).StartsWith("kernel=", StringComparison.Ordinal) &&
                new[] { SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName }.All(name => File.Exists(GetPath(copy, name)))) return copy;
        }

        throw new AssertFailedException("The machine does not start.");
    }

    private void AssertComplete(char copy, string generation)
    {
        SystemImageInfo image = SystemImageInfo.Parse(File.ReadAllBytes(GetPath(copy, SystemDiskLayout.ImageInfoFileName)));
        Assert.AreEqual(generation, image.Generation);
        Assert.AreEqual($"quiet of-{generation}", image.CommandLine);
        CollectionAssert.AreEqual(SystemDiskLayout.CreateBootConfig(copy, image.CommandLine), File.ReadAllBytes(GetPath(copy, SystemDiskLayout.BootConfigFileName)));
        Assert.AreEqual(image.Os, SystemImageFile.FromBytes(File.ReadAllBytes(GetOsPath(copy)).AsSpan(0, (int)image.Os.Length)));
        Assert.AreEqual(image.Kernel, SystemImageFile.FromBytes(File.ReadAllBytes(GetPath(copy, SystemDiskLayout.KernelFileName))));
        Assert.AreEqual(image.Initramfs, SystemImageFile.FromBytes(File.ReadAllBytes(GetPath(copy, SystemDiskLayout.InitramfsFileName))));
    }

    private sealed class PowerCutException : Exception;

    /// <summary>A version of the system whose files are larger than one part of a copy, and differ from those of other versions.</summary>
    private sealed class TestImage : ISystemImageSource
    {
        private readonly byte[] _os;
        private readonly byte[] _kernel;
        private readonly byte[] _initramfs;

        public TestImage(string generation)
        {
            var random = new Random(generation[^1]);
            _os = new byte[(3 << 20) + 4096];
            _kernel = new byte[(1 << 20) + 100 + generation[^1]];
            _initramfs = new byte[5000 - generation[^1]];
            foreach (byte[] content in new[] { _os, _kernel, _initramfs }) random.NextBytes(content);
            string architecture = SystemImageInfo.CurrentArchitecture;
            Image = new SystemImageInfo(1, "1.0", generation, architecture, $"quiet of-{generation}", SystemImageFile.FromBytes(_os), SystemImageFile.FromBytes(_kernel), SystemImageFile.FromBytes(_initramfs));
        }

        public string? Damaged { get; init; }

        public bool IsShort { get; init; }

        public SystemImageInfo Image { get; set; }

        public Stream OpenOs() => Open("os", _os);

        public Stream OpenKernel() => Open("kernel", _kernel);

        public Stream OpenInitramfs() => Open("initramfs", _initramfs);

        private MemoryStream Open(string part, byte[] content)
        {
            if (part != Damaged) return new MemoryStream(content);
            byte[] damaged = IsShort ? content[..^1] : [.. content];
            damaged[^1] ^= 1;
            return new MemoryStream(damaged);
        }
    }
}
