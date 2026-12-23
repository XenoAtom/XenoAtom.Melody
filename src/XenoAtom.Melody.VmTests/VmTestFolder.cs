// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The folder of one test in <c>out/vm-tests/tests</c>: its disks, and one folder per virtual machine.
/// </summary>
internal sealed class VmTestFolder
{
    private const string PropertyName = "Melody.VmTestFolder";
    private const string MachineName = "test-vm";

    private readonly TestContext _context;
    private readonly List<MelodyVm> _machines = [];
    private readonly Lazy<PcKey> _key;
    private int _diskCount;
    private int _vmCount;
    private int _folderCount;

    private VmTestFolder(TestContext context, string path)
    {
        _context = context;
        Path = path;
        _key = new Lazy<PcKey>(() => PcKey.LoadOrCreate(Home));
    }

    /// <summary>
    /// Gets the folder of the running test.
    /// </summary>
    /// <exception cref="InvalidOperationException">The class of the test does not derive from <see cref="VmTest"/>.</exception>
    public static VmTestFolder Current
    {
        get
        {
            // Experimental in MSTest. Without it, a test has to pass its context to each disk and machine.
#pragma warning disable MSTESTEXP
            var context = TestContext.Current;
#pragma warning restore MSTESTEXP
            return context is not null && Find(context) is { } folder
                ? folder
                : throw new InvalidOperationException($"A test that uses a virtual machine must be in a class that derives from {nameof(VmTest)}.");
        }
    }

    /// <summary>
    /// Gets the full path.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Gets what the test has instead of the folder of the user, with the key of this PC and the machines that it knows. A program gets it with <see cref="MelodyHome.Variable"/>.
    /// </summary>
    public string Home => System.IO.Path.Combine(Path, "home");

    /// <summary>
    /// Gets the key of this PC. All machines of the test are paired with it.
    /// </summary>
    public PcKey Key => _key.Value;

    /// <summary>
    /// Gets the file with the pairing that all machines of the test have.
    /// </summary>
    public string PairingPath => System.IO.Path.Combine(Home, PairingFile.FileName);

    /// <summary>
    /// Gets the pairing that all machines of the test have. The first call creates it.
    /// </summary>
    public PairingFile Pair() => VmPairing.Prepare(PairingPath, MachineName, Key);

    /// <summary>
    /// Gets a token that is canceled when the test run is.
    /// </summary>
    public CancellationToken CancellationToken => _context.CancellationToken;

    public static VmTestFolder? Find(TestContext context)
        => context.Properties.TryGetValue(PropertyName, out var folder) ? (VmTestFolder?)folder : null;

    public static void Create(TestContext context)
    {
        // Rows of one test method have the same name and run at the same time.
        var name = $"{context.FullyQualifiedTestClassName!.Split('.')[^1]}.{context.TestName}";
        lock (PropertyName)
        {
            var path = System.IO.Path.Combine(VmRun.Current.TestsFolder, name);
            for (var number = 2; Directory.Exists(path); number++) path = System.IO.Path.Combine(VmRun.Current.TestsFolder, $"{name}-{number}");
            Directory.CreateDirectory(path);
            context.Properties[PropertyName] = new VmTestFolder(context, path);
        }
    }

    public string NewDiskPath(string extension) => System.IO.Path.Combine(Path, $"disk-{Interlocked.Increment(ref _diskCount)}{extension}");

    public string NewVmFolder() => Directory.CreateDirectory(System.IO.Path.Combine(Path, $"vm-{Interlocked.Increment(ref _vmCount)}")).FullName;

    public string NewFolder(string name) => Directory.CreateDirectory(System.IO.Path.Combine(Path, $"{name}-{Interlocked.Increment(ref _folderCount)}")).FullName;

    /// <summary>
    /// Gets whether a machine of the test was not ended.
    /// </summary>
    public bool HasRunningVm
    {
        get
        {
            lock (_machines) return _machines.Exists(static vm => !vm.IsDisposed);
        }
    }

    public void Add(MelodyVm vm)
    {
        lock (_machines) _machines.Add(vm);
    }

    /// <summary>
    /// Ends what the test left running. Then removes the folder, or keeps it and shows the consoles when the test failed.
    /// </summary>
    public async Task EndAsync()
    {
        MelodyVm[] machines;
        lock (_machines) machines = [.. _machines];
        foreach (var vm in machines) await vm.DisposeAsync();
        if (_key.IsValueCreated) _key.Value.Dispose();

        if (_context.CurrentTestOutcome == UnitTestOutcome.Passed)
        {
            Delete(Path);
            return;
        }

        foreach (var disk in Directory.EnumerateFiles(Path, "disk-*")) DeleteFile(disk);
        foreach (var vm in machines)
        {
            _context.WriteLine($"{vm.Folder}{Environment.NewLine}{vm.Console.LastLines()}");
            if (File.Exists(vm.SerialLogPath)) _context.AddResultFile(vm.SerialLogPath);
            if (File.Exists(vm.LastScreenPath))
            {
                try
                {
                    var screenshot = System.IO.Path.Combine(vm.Folder, "screenshot.png");
                    await File.WriteAllBytesAsync(screenshot, PpmToPngConverter.Convert(await File.ReadAllBytesAsync(vm.LastScreenPath)));
                    File.Delete(vm.LastScreenPath);
                    _context.AddResultFile(screenshot);
                }
                catch (InvalidDataException exception)
                {
                    _context.WriteLine($"{vm.LastScreenPath}: {exception.Message}"); // QEMU ended while it wrote the picture.
                }
            }
        }
    }

    /// <summary>
    /// Deletes a folder with its content.
    /// </summary>
    public static void Delete(string path) => Retry(() =>
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    });

    /// <summary>
    /// Deletes a file.
    /// </summary>
    public static void DeleteFile(string path) => Retry(() => File.Delete(path));

    // Windows can refuse for a moment after the process that used a file ended.
    private static void Retry(Action delete)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception exception) when (attempt < 20 && exception is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }
}
