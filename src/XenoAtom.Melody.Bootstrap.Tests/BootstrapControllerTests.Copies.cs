// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.Bootstrap.Tests;

/// <summary>
/// The two copies of the system: which boot is a trial, how it ends, and what the next one says about it.
/// </summary>
public sealed partial class BootstrapControllerTests
{
    private const string Esp = "melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10";

    private static readonly Dictionary<string, Action<FakeBootstrapPlatform>> Failures = new()
    {
        ["early mounts"] = static platform => platform.OnEarlyMounts = static () => throw new IOException("the reason"),
        ["no root"] = static platform => platform.OnEnterSystemRoot = static () => false,
        ["no disk"] = static platform => platform.OnMountPersistentStorage = static () => NoDisk,
        ["a blank disk"] = static platform => platform.OnMountPersistentStorage = static () => StorageResult.NotPrepared("/dev/vda"),
        ["a damaged disk"] = static platform => platform.OnMountPersistentStorage = static () => throw new IOException("the reason"),
        ["System does not start"] = static platform => platform.OnLaunchSystem = static (_, _) => throw new IOException("the reason"),
        ["System ends"] = static platform => platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: false),
    };

    public static IEnumerable<object[]> FailureNames => Failures.Keys.Select(static name => new object[] { name });

    [TestMethod]
    [DynamicData(nameof(FailureNames))]
    public async Task A_copy_on_trial_restarts_at_the_first_problem(string failure)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        Failures[failure](boot.Platform);

        // Nobody answers the console.
        string console = await boot.RunAsync("");

        Assert.AreEqual(RebootCommand.Restart, boot.Platform.ExecutedReboot);
        Assert.DoesNotContain("CONSOLE OF PID 1", console);
        Assert.IsTrue(boot.Platform.Targets.TrueForAll(static target => target.IsNormal));
        Assert.AreEqual(1, boot.Platform.MountsForLog, "The other copy must find the reason on the disk.");
        Assert.AreEqual(0, boot.Platform.ConfirmedImages);
        Assert.AreEqual(0, boot.Store.LoadBootRecord(out _).ConfirmedFailures, "When this copy is tried again, it gets the same chance.");
        Assert.Contains("Copy B of the system failed its trial: ", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    [DataRow("A")]
    [DataRow("A,fallback")]
    [DataRow("B,only")]
    public async Task Another_copy_never_restarts_by_itself(string copy)
    {
        using var logs = new TestLog();
        foreach (string failure in Failures.Keys)
        {
            await using var boot = new CopyBoot("melody.copy=" + copy);
            Failures[failure](boot.Platform);
            boot.Platform.OnLaunchImage = static (id, _) => new FakeSystemHandle(99, id, becomesReady: false);

            string console = await boot.RunAsync("poweroff\n");

            Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot, failure);
            Assert.Contains("CONSOLE OF PID 1", console, failure);
            Assert.AreEqual(0, boot.Platform.MountsForLog, failure);
        }
    }

    [TestMethod]
    public async Task A_trial_ends_when_System_is_ready()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        boot.Platform.OnConfirmImage = () => Assert.AreEqual("os-1", boot.Store.LoadBootRecord(out _).ConfirmedGenerationId);
        boot.Platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: true, exitAfterReadyCode: 1);

        // System ends three times after it was ready, as in any other boot, and then in the rescue mode.
        string console = await boot.RunAsync("poweroff\n");

        Assert.AreEqual(1, boot.Platform.ConfirmedImages);
        Assert.HasCount(6, boot.Platform.LaunchedGenerations);
        Assert.Contains("CONSOLE OF PID 1", console);
        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
    }

    [TestMethod]
    public async Task System_goes_on_when_its_copy_cannot_be_confirmed()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        boot.Platform.OnConfirmImage = static () => throw new IOException("the disk is full");
        boot.Platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        Assert.AreEqual(RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
        Assert.Contains("the disk is full", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    public async Task The_panics_of_the_other_copy_do_not_end_a_trial()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial");
        boot.Platform.PreviousPanics = 4;
        boot.Platform.OnLaunchSystem = (id, _) => new FakeSystemHandle(99, id, becomesReady: true, onAfterReady: () => boot.Controller.RequestShutdown());

        await boot.RunAsync("");

        Assert.AreEqual(1, boot.Platform.ConfirmedImages);
    }

    [TestMethod]
    public async Task A_trial_opens_the_console_when_somebody_asks_for_it()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial melody.recovery=console");
        boot.Platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: false);

        string console = await boot.RunAsync("status\nretry\n");

        Assert.Contains("Copy of the system:   B (Trial)", console);
        Assert.HasCount(1, boot.Platform.LaunchedGenerations);
        Assert.AreEqual(RebootCommand.Restart, boot.Platform.ExecutedReboot);
    }

    [TestMethod]
    public async Task The_next_copy_tells_once_that_a_trial_failed()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A melody.recovery=console");
        new SystemTrial('B', "os-2", new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero)).Save(boot.Folder);

        await boot.RunAsync("poweroff\n");

        Assert.Contains("Copy B of the system, with generation 'os-2', did not pass its trial of 2026-12-23 10:00:00 UTC. Copy A runs again.", SystemLog.FormatRecent(100));
        Assert.IsTrue(SystemTrial.Load(boot.Folder)!.Failed);

        using var laterLogs = new TestLog();
        await using var again = new CopyBoot("melody.copy=A melody.recovery=console", boot.Folder);
        await again.RunAsync("poweroff\n");
        Assert.DoesNotContain("did not pass its trial", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    [DataRow("B,trial", true)]
    [DataRow("B,only", true)]
    [DataRow("B", false)]
    public async Task A_copy_does_not_call_its_own_trial_a_failure(string copy, bool kept)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy={copy} melody.recovery=console");
        new SystemTrial('B', "os-2", DateTimeOffset.UnixEpoch).Save(boot.Folder);

        await boot.RunAsync("poweroff\n");

        // As the default copy, it was confirmed just before the power went.
        Assert.AreEqual(kept, SystemTrial.Load(boot.Folder) is { Failed: false });
        Assert.DoesNotContain("did not pass its trial", SystemLog.FormatRecent(100));
    }

    [TestMethod]
    [DataRow("A", "Copy A of the system runs.")]
    [DataRow("B,trial", "Copy B of the system is on trial.")]
    [DataRow("A,fallback", "Copy B of the system was ordered, but it cannot be started: its files are missing or damaged. Copy A runs.")]
    [DataRow("B,only", "Copy A of the system, the default one, cannot be started: its files are missing or damaged. Copy B runs.")]
    public async Task The_log_tells_why_a_copy_runs(string copy, string expected)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot($"melody.copy={copy} melody.recovery=console");
        await boot.RunAsync("poweroff\n");
        Assert.Contains(expected, SystemLog.FormatRecent(100));
    }

    [TestMethod]
    public async Task Rollback_leaves_an_unconfirmed_trial_without_another_firmware_order()
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=B,trial melody.recovery=console");
        boot.Platform.OtherCopy = (false, "The firmware is unavailable.");

        string console = await boot.RunAsync("rollback\npoweroff\n");

        Assert.AreEqual(RebootCommand.Restart, boot.Platform.ExecutedReboot);
        Assert.Contains("Copy A of the system is the default one.", console);
        Assert.DoesNotContain("The firmware is unavailable.", console);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task A_rollback_without_another_generation_starts_the_other_copy(bool exists)
    {
        using var logs = new TestLog();
        await using var boot = new CopyBoot("melody.copy=A");
        boot.Platform.OtherCopy = (exists, "about copy B");
        boot.Platform.OnLaunchSystem = static (id, _) => new FakeSystemHandle(99, id, becomesReady: false);

        string console = await boot.RunAsync("rollback\npoweroff\n");

        Assert.Contains("about copy B", console);
        Assert.AreEqual(exists ? RebootCommand.Restart : RebootCommand.PowerOff, boot.Platform.ExecutedReboot);
    }

    // One boot of a copy whose image has the generation os-1.
    private sealed class CopyBoot : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("melody-copies-").FullName;
        private readonly StringWriter _output = new();
        private readonly BootConfig _config;

        public CopyBoot(string commandLine, string? folder = null)
        {
            Folder = folder ?? Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
            string image = Path.Combine(_root, "image");
            var files = new BootstrapControllerOptions().RequiredSystemFiles;
            string generation = Directory.CreateDirectory(Path.Combine(image, "gen-os-1")).FullName;
            foreach (string file in files) File.WriteAllText(Path.Combine(generation, file), "{}");

            _config = BootConfig.Parse($"{commandLine} {Esp}");
            Store = new GenerationStore(Folder);
            Store.UseImage(image);
            Platform = new FakeBootstrapPlatform();
        }

        public string Folder { get; }

        public GenerationStore Store { get; }

        public FakeBootstrapPlatform Platform { get; }

        public BootstrapController Controller { get; private set; } = null!;

        public BootstrapControllerOptions Options { get; } = new() { SupervisionPollInterval = TimeSpan.FromMilliseconds(1) };

        public async Task<string> RunAsync(string input)
        {
            Controller = new BootstrapController(_config, Store, Platform, new StringReader(input), _output, Options);
            await Controller.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return _output.ToString();
        }

        public ValueTask DisposeAsync()
        {
            Directory.Delete(_root, recursive: true);
            return default;
        }
    }
}
