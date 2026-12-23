// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;

[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// One run of the tests: its settings, and the folder <c>out/vm-tests</c> that belongs to one run at a time.
/// </summary>
internal sealed class VmRun
{
    private static readonly Lazy<VmRun> CurrentRun = new(static () => new VmRun());
    private static readonly TimeSpan OtherRunTimeout = TimeSpan.FromMinutes(10);

    // The system releases the lock when this process ends, however it ends.
    private readonly FileStream _lock;

    private VmRun()
    {
        RepositoryRoot = FindRepositoryRoot();
        Folder = Path.Combine(RepositoryRoot, "out", "vm-tests");
        TestsFolder = Path.Combine(Folder, "tests");
        // A machine has two processors, and is busy with both of them for only a part of its time.
        Slots = new VmSlots(ReadNumber("MELODY_VM_COUNT", Math.Clamp(Environment.ProcessorCount / 5, 3, 6)));
        TimeoutFactor = ReadNumber("MELODY_VM_TIMEOUT_FACTOR", 1);
        Directory.CreateDirectory(Folder);
        _lock = TakeLock(Path.Combine(Folder, ".lock"));
        RemoveLeftovers();
    }

    /// <summary>
    /// Gets the run. The first call waits for another run in the same checkout, and removes what an interrupted one left.
    /// </summary>
    public static VmRun Current => CurrentRun.Value;

    /// <summary>
    /// Gets the logger of the image builder.
    /// </summary>
    public static Logger Log { get; } = LogManager.GetLogger("VmTests");

    /// <summary>
    /// Gets the architecture of the machines. It is that of this computer, because the emulation of another one is too slow for the tests.
    /// </summary>
    public static TargetArchitecture Architecture { get; } = QemuProfileOptions.DetectNativeGuestArchitecture();

    /// <summary>
    /// Gets the folder of the checkout.
    /// </summary>
    public string RepositoryRoot { get; }

    /// <summary>
    /// Gets <c>out/vm-tests</c>.
    /// </summary>
    public string Folder { get; }

    /// <summary>
    /// Gets the folder with one folder per test.
    /// </summary>
    public string TestsFolder { get; }

    /// <summary>
    /// Gets the free places for virtual machines.
    /// </summary>
    public VmSlots Slots { get; }

    /// <summary>
    /// Gets by what the limits of the waits and of the build of an image are multiplied.
    /// </summary>
    public int TimeoutFactor { get; }

    /// <summary>
    /// Says why this computer cannot run the tests.
    /// </summary>
    /// <returns>The reason, or <see langword="null"/> when it can.</returns>
    public static string? WhyUnavailable()
    {
        if (Environment.GetEnvironmentVariable("MELODY_VM_TESTS") == "0") return "MELODY_VM_TESTS=0 turns off the tests that start a virtual machine.";
        return QemuProfileBuilder.FindQemuExecutable(Architecture) is null ? $"QEMU ({(Architecture == TargetArchitecture.X64 ? "qemu-system-x86_64" : "qemu-system-aarch64")}) is not installed." : null;
    }

    /// <summary>
    /// Creates the settings that the tests and <c>melody-builder dev</c> share.
    /// </summary>
    /// <param name="imageFolder">The folder of the image.</param>
    /// <returns>The options, without those of one virtual machine.</returns>
    public MelodyDevOptions CreateOptions(string imageFolder) => new()
    {
        LockPath = Path.Combine(RepositoryRoot, "substrate.lock.json"),
        CacheDirectory = Path.Combine(RepositoryRoot, ".melody-cache"),
        OutputDirectory = imageFolder,
        TargetArchitecture = Architecture,
        ArtifactsDirectory = Path.Combine(Folder, "artifacts"),
        Headless = true,
        AutoInstallQemu = false,
    };

    private static string FindRepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "substrate.lock.json"))) return folder.FullName;
        }

        throw new DirectoryNotFoundException($"No folder above '{AppContext.BaseDirectory}' contains substrate.lock.json.");
    }

    private static int ReadNumber(string variable, int defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        return int.TryParse(value, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : throw new InvalidOperationException($"{variable} must be a positive number, not '{value}'.");
    }

    private static FileStream TakeLock(string path)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception)
            {
                if (TimeProvider.System.GetElapsedTime(started) > OtherRunTimeout)
                    throw new TimeoutException($"Another run of the VM tests holds '{path}' for more than {OtherRunTimeout.TotalMinutes} minutes.", exception);
                Thread.Sleep(250);
            }
        }
    }

    private void RemoveLeftovers()
    {
        if (!Directory.Exists(TestsFolder)) return;
        var isUsed = false;
        foreach (var vmFolder in Directory.GetDirectories(TestsFolder, "vm-*", SearchOption.AllDirectories))
        {
            var options = CreateOptions(Folder);
            options.VmStateDirectory = vmFolder;
            var stateFolder = MelodyDevOrchestrator.ResolveVmStateDirectory(options, QemuProfileOptions.DetectCurrentHostPlatform());
            if (QemuRunner.StopLeftover(stateFolder)) VmTestFolder.Delete(stateFolder); // Not always below the folder of the tests, see MelodyVm.KeepSerialLog.
            else isUsed = true;
        }

        // A test whose folder is still there gets another one.
        if (!isUsed) VmTestFolder.Delete(TestsFolder);
    }
}
