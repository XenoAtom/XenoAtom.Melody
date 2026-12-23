// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Vulkan;
using XenoAtom.Melody.Input;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.DemoApp;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Linux;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class MelodySystemHostTests
{
    [TestMethod]
    public async Task CancellationDuringFirstFrame_IsNotReady()
    {
        using var cts = new CancellationTokenSource();
        int ready = 0;
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200), onPresent: cts.Cancel);
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(),
            SwapchainOverride = swapchain,
            OnReady = () => ready++,
            EnableLinuxInputDevices = false,
        });
        Assert.AreEqual(SystemEnd.Stop, await host.RunAsync(cts.Token));
        Assert.IsFalse(host.IsReady);
        Assert.AreEqual(0, ready);
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task Teardown_RevokesLeasesAndDisposesInputAndSurfacesBeforeDisplay()
    {
        MelodySystemHost? host = null;
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200), onDispose: () =>
        {
            Assert.IsNotNull(host);
            Assert.AreEqual(0, host.Broker.GetActiveLeases().Count);
            Assert.IsNull(host.InputManager);
            int closed = 0;
            using var fd = OwnedFd.CreateForTesting(123, _ => { closed++; return 0; });
            SurfaceValidationResult result = host.SurfaceTable.TryRegisterSurface(DemoSurfacePattern.CreateDescriptor(1),
                [fd], null, null, out _);
            Assert.AreEqual(SurfaceValidationError.QuotaExceeded, result.Error, "Table must already be disposed.");
            Assert.AreEqual(1, closed);
        });
        using (host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-order",
            PolicyFilePath = null,
            BootConfig = new BootConfig(),
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            MaxFrames = 0,
        }))
        {
            PolicyEvaluationResult registration = host.Broker.RegisterComponent(DemoAppLauncher.CreateDemoAppManifest(),
                123, 65534, 65534, out _);
            Assert.IsTrue(registration.IsAllowed);
            await host.RunAsync();
        }
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task FirstFrameFailure_IsNotReady_AndCleansPartialInitialization()
    {
        int ready = 0;
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200), failPresent: true);
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(),
            SwapchainOverride = swapchain,
            OnReady = () => ready++,
            EnableLinuxInputDevices = false,
        });
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.RunAsync());
        Assert.AreEqual(0, ready);
        Assert.IsFalse(host.IsReady);
        Assert.IsNull(host.InputManager);
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task DisplayDisposalFailure_StillClearsState_AndReportsFatalExit()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
            onDispose: () => throw new IOException("display teardown failed"));
        var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(),
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            MaxFrames = 0,
        });
        await Assert.ThrowsExactlyAsync<AggregateException>(() => host.RunAsync());
        Assert.IsNull(host.Renderer);
        Assert.IsFalse(host.IsInitialized);
        Assert.AreEqual(SystemEnd.Failure, host.End);
        await Assert.ThrowsExactlyAsync<AggregateException>(() => host.DisposeAsync().AsTask());
    }

    [TestMethod]
    [DataRow("true")]
    [DataRow("True")]
    [DataRow("TRUE")]
    [DataRow("yes")]
    [DataRow(" 1")]
    [DataRow("")]
    public void DevChannelEnvironment_RequiresExactNumericOne(string value)
    {
        Assert.IsFalse(MelodySystemHost.ApplyBootEnvironment(new BootConfig(devChannelEnabled: true), value, null).DevChannelEnabled);
        Assert.IsTrue(MelodySystemHost.ApplyBootEnvironment(new BootConfig(), "1", null).DevChannelEnabled);
        Assert.IsTrue(MelodySystemHost.ApplyBootEnvironment(new BootConfig(devChannelEnabled: true), null, null).DevChannelEnabled);
    }

    [TestMethod]
    public void Ready_ComesAfterFirstFrameBrokerAndInput()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
        MelodySystemHost? host = null;
        int ready = 0;
        Action onReady = () =>
        {
            ready++;
            Assert.IsNotNull(host);
            Assert.AreEqual(1, swapchain.PresentedFrames);
            Assert.IsNotNull(host.InputManager);
            Assert.AreEqual(2, host.Broker.ActiveCatalog.Rules.Count);
            Assert.IsFalse(host.IsReady);
        };
        using (host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(),
            SwapchainOverride = swapchain,
            OnReady = onReady,
            EnableLinuxInputDevices = false,
        }))
        {
            host.Initialize();
            host.Initialize();
            Assert.IsTrue(host.IsReady);
            Assert.AreEqual(1, ready);
        }
    }

    [TestMethod]
    public async Task ConcurrentSelfTests_Coalesce_AndFrameLimitCancelsAndJoinsBeforeDisplayDisposal()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-lifetime-").FullName;
        try
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            bool finished = false;
            var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
            var runner = new FakeSelfTestRunner(async (_, token) =>
            {
                using var callback = token.Register(() => throw new InvalidOperationException("test cancellation callback"));
                Interlocked.Increment(ref calls);
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    await release.Task;
                    Assert.IsFalse(swapchain.IsDisposed);
                    finished = true;
                }
                return (0, "", false);
            });
            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                PolicyFilePath = null,
                BootConfig = new BootConfig(devChannelEnabled: false),
                SwapchainOverride = swapchain,
                EnableLinuxInputDevices = false,
                MaxFrames = 0,
                SelfTestService = new DotNetSelfTestService(new DotNetSelfTestOptions { TempRootDirectory = tempRoot }, runner),
            });
            host.Initialize();
            Task<DotNetSelfTestResult> first = host.TriggerSelfTestAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task<DotNetSelfTestResult> second = host.TriggerSelfTestAsync();
                Assert.AreSame(first, second);
                Task<SystemEnd> run = host.RunAsync();
                release.TrySetResult();
                await run.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                release.TrySetResult();
                host.RequestShutdown();
            }
            Assert.IsTrue(finished);
            Assert.AreEqual(1, calls);
            Assert.IsTrue(swapchain.IsDisposed);
            Assert.ThrowsExactly<ObjectDisposedException>(() => host.TriggerSelfTestAsync());
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task ConcurrentRunIsRejected_AndDisposeJoinsTheRunningHost()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
        var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(devChannelEnabled: false),
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            FrameInterval = TimeSpan.FromSeconds(30),
        });
        host.Initialize();
        Task<SystemEnd> run = host.RunAsync();
        try
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => host.RunAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await Task.Run(host.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsTrue(run.IsCompletedSuccessfully);
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task FailedReadiness_DoesNotLeaveInitializedHostOrDisplay()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            PolicyFilePath = null,
            BootConfig = new BootConfig(devChannelEnabled: false),
            SwapchainOverride = swapchain,
            OnReady = static () => throw new IOException("not ready"),
            EnableLinuxInputDevices = false,
            MaxFrames = 0,
        });
        await Assert.ThrowsExactlyAsync<IOException>(() => host.RunAsync());
        Assert.IsFalse(host.IsReady);
        Assert.IsFalse(host.IsInitialized);
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task HostStartup_IsReadyAfterInitialization_AndDisposesSwapchainOnShutdown()
    {
        const string generationId = "gen-test-0042";
        int ready = 0;
        using var logWriter = new StringWriter();
        using var logs = new TestLog(logWriter);
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(640, 360));

        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = generationId,
            BootConfig = new BootConfig(mode: MelodyBootMode.Dev, devChannelEnabled: false),
            OnReady = () => ready++,
            PolicyFilePath = null,
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            FrameInterval = TimeSpan.Zero,
            MaxFrames = 2,
        });

        // It must NEVER be ready before Initialize() / RunAsync().
        Assert.IsFalse(host.IsReady);
        Assert.AreEqual(0, ready);

        Assert.AreEqual(SystemEnd.Stop, await host.RunAsync());
        Assert.IsTrue(host.IsReady);
        Assert.AreEqual(1, ready);

        // Initial frame during Initialize() + 2 loop frames = 3 presented frames.
        Assert.IsTrue(swapchain.PresentedFrames >= 3);

        // Clean shutdown must dispose swapchain (releasing DRM master / CRTC on Linux).
        Assert.IsTrue(swapchain.IsDisposed);
        Assert.IsNull(host.Renderer);
        StringAssert.Contains(logWriter.ToString(), "Stage 2 teardown complete");
    }

    [TestMethod]
    public void InteractiveInput_KeyboardAndButtonClicks_UpdateDashboardStateAndChangeRgbaPixels()
    {
        const int width = 1024;
        const int height = 600;
        var swapchain = LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height);

        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-interactive-1",
            BootConfig = new BootConfig(mode: MelodyBootMode.Dev, devChannelEnabled: false),
            PolicyFilePath = null,
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            ExitOnRebuildRequest = false,
        });

        host.Initialize();
        Assert.IsNotNull(host.Renderer);

        byte[] frameBefore = new byte[width * height * 4];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frameBefore));

        // 1. Type "HI" on keyboard and step frame.
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.Key, 35, KeyTransition.Press, KeyModifiers.LeftShift, 'H', 0, 0, 100));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.Key, 23, KeyTransition.Press, KeyModifiers.LeftShift, 'I', 0, 0, 200));
        host.StepOnce();

        Assert.AreEqual("HI", host.Renderer.State.TypedTextString);

        byte[] frameAfterTyping = new byte[width * height * 4];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frameAfterTyping));
        Assert.IsFalse(frameBefore.AsSpan().SequenceEqual(frameAfterTyping), "Typing must visibly alter rendered RGBA pixels.");

        // 2. Move pointer to PING button center and click it.
        DiagnosticRect pingRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.Ping);
        int pingCx = pingRect.X + (pingRect.Width / 2);
        int pingCy = pingRect.Y + (pingRect.Height / 2);

        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerMoveAbsolute, 0, KeyTransition.Release, KeyModifiers.None, null, pingCx, pingCy, 300));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Press, KeyModifiers.None, null, pingCx, pingCy, 310));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Release, KeyModifiers.None, null, pingCx, pingCy, 320));
        host.StepOnce();

        Assert.AreEqual(1, host.Renderer.State.PingCount);
        Assert.AreEqual(pingCx, host.Renderer.State.PointerX);
        Assert.AreEqual(pingCy, host.Renderer.State.PointerY);

        // 3. Move pointer to CYCLE THEME button center and click it -> must switch theme and visibly change pixels!
        DiagnosticTheme initialTheme = host.Renderer.State.Theme;
        DiagnosticRect themeRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.CycleTheme);
        int themeCx = themeRect.X + (themeRect.Width / 2);
        int themeCy = themeRect.Y + (themeRect.Height / 2);

        byte[] frameBeforeTheme = new byte[width * height * 4];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frameBeforeTheme));

        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerMoveAbsolute, 0, KeyTransition.Release, KeyModifiers.None, null, themeCx, themeCy, 400));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Press, KeyModifiers.None, null, themeCx, themeCy, 410));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Release, KeyModifiers.None, null, themeCx, themeCy, 420));
        host.StepOnce();

        Assert.AreNotEqual(initialTheme, host.Renderer.State.Theme);
        byte[] frameAfterTheme = new byte[width * height * 4];
        Assert.IsTrue(swapchain.TryCopyLastFrameRgba(frameAfterTheme));
        Assert.IsFalse(frameBeforeTheme.AsSpan().SequenceEqual(frameAfterTheme), "Cycling theme must visibly alter rendered RGBA pixels.");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ClickingRebuildButton_CompilesAndStartsTheResult(bool succeeds)
    {
        const int width = 800;
        const int height = 600;
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height));

        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-rebuild-btn",
            BootConfig = new BootConfig(),
            PolicyFilePath = null,
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            ExitOnRebuildRequest = true,
            RebuildExecutor = async cancellationToken =>
            {
                // The dashboard goes on meanwhile.
                int frames = swapchain.PresentedFrames;
                while (swapchain.PresentedFrames < frames + 3) await Task.Delay(1, cancellationToken);
                return new RebuildResult(succeeds, succeeds ? "gen-next" : null, TimeSpan.FromSeconds(1), "output");
            },
            FrameInterval = TimeSpan.FromMilliseconds(5),
        });

        DiagnosticRect rebuildRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.Rebuild);
        int rx = rebuildRect.X + (rebuildRect.Width / 2);
        int ry = rebuildRect.Y + (rebuildRect.Height / 2);

        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerMoveAbsolute, 0, KeyTransition.Release, KeyModifiers.None, null, rx, ry, 100));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Press, KeyModifiers.None, null, rx, ry, 110));
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Release, KeyModifiers.None, null, rx, ry, 120));

        Task<SystemEnd> run = host.RunAsync();
        if (!succeeds)
        {
            while (host.Renderer?.State.SelfBuildStatus != "REBUILD FAILED, SEE THE LOG") await Task.Delay(1);
            Assert.IsFalse(run.IsCompleted);
            host.RequestShutdown();
        }

        Assert.AreEqual(succeeds ? SystemEnd.Restart : SystemEnd.Stop, await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(succeeds ? "gen-next" : null, host.NextGeneration);
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task PowerButton_SwitchesTheMachineOff()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            BootConfig = new BootConfig(),
            PolicyFilePath = null,
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
            FrameInterval = TimeSpan.FromMilliseconds(5),
        });
        host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.Key, UsKeyMap.KeyPower, KeyTransition.Press, KeyModifiers.None, null, 0, 0, 100));
        Assert.AreEqual(SystemEnd.PowerOff, await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsTrue(swapchain.IsDisposed);
    }

    [TestMethod]
    public async Task ShutdownBeforeTheRun_KeepsItsReason()
    {
        var swapchain = new TrackingSwapchain(LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200));
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            BootConfig = new BootConfig(),
            PolicyFilePath = null,
            SwapchainOverride = swapchain,
            EnableLinuxInputDevices = false,
        });
        host.RequestShutdown(SystemEnd.Failure);
        host.RequestShutdown(SystemEnd.PowerOff);
        Assert.IsTrue(host.ShutdownToken.IsCancellationRequested);
        Assert.AreEqual(SystemEnd.Failure, await host.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.IsFalse(host.IsReady);
        Assert.AreEqual(0, swapchain.PresentedFrames);
    }

    [TestMethod]
    public async Task DotNetSelfTestService_ExecutesOfflineRestoreBuildRunAndCleansTempDir()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-selftest-unit-").FullName;
        string fakeFeed = Path.Combine(tempRoot, "packages");
        Directory.CreateDirectory(fakeFeed);
        try
        {
            var recorded = new List<SelfTestProcessInvocation>();
            var runner = new FakeSelfTestRunner((inv, _) =>
            {
                recorded.Add(inv);
                if (inv.Arguments[0] == "restore")
                {
                    return Task.FromResult((0, "Restored offline.", false));
                }

                if (inv.Arguments[0] == "build")
                {
                    return Task.FromResult((0, "Build succeeded.", false));
                }

                return Task.FromResult((0, $"{DotNetSelfTestService.ExpectedOutputMarker}11.0.0\n", false));
            });

            var service = new DotNetSelfTestService(
                new DotNetSelfTestOptions
                {
                    DotnetExecutable = "/usr/dotnet/dotnet",
                    DotnetRoot = "/usr/dotnet",
                    PackagesFeedDirectory = fakeFeed,
                    TempRootDirectory = Path.Combine(tempRoot, "work"),
                },
                runner);

            DotNetSelfTestResult result = await service.RunAsync();
            Assert.IsTrue(result.Succeeded, result.Output);
            Assert.AreEqual(0, result.ExitCode);
            StringAssert.StartsWith(result.Summary, "PASS");
            Assert.AreEqual(3, recorded.Count);

            // Step 1: offline restore with --source and --configfile and --disable-build-servers.
            Assert.AreEqual("restore", recorded[0].Arguments[0]);
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "--source");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), fakeFeed);
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "--disable-build-servers");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryBuildProps=false");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryBuildTargets=false");
            CollectionAssert.Contains(recorded[0].Arguments.ToList(), "-p:ImportDirectoryPackagesProps=false");

            // Step 2: build --no-restore.
            Assert.AreEqual("build", recorded[1].Arguments[0]);
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "--no-restore");
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "-p:ImportDirectoryBuildProps=false");
            CollectionAssert.Contains(recorded[1].Arguments.ToList(), "-p:ImportDirectoryBuildTargets=false");

            // Step 3: direct dll execution (no dotnet run rebuild).
            StringAssert.EndsWith(recorded[2].Arguments[0], "SelfTest.dll");

            // Verify SDK environment never sets invariant globalization and isolates telemetry.
            Assert.IsFalse(recorded[0].Environment.ContainsKey("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));
            Assert.AreEqual("1", recorded[0].Environment["DOTNET_CLI_TELEMETRY_OPTOUT"]);
            Assert.AreEqual("1", recorded[0].Environment["DOTNET_EnableWriteXorExecute"]);

            // Temp run directory must be cleaned up.
            string workParent = Path.Combine(tempRoot, "work");
            if (Directory.Exists(workParent))
            {
                Assert.AreEqual(0, Directory.GetDirectories(workParent).Length);
            }
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task ClickingSelfTestButton_TriggersDotNetSelfTestAndUpdatesTelemetry()
    {
        const int width = 1024;
        const int height = 600;
        string tempRoot = Directory.CreateTempSubdirectory("melody-selftest-ui-").FullName;
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new FakeSelfTestRunner((inv, _) =>
            {
                if (inv.Arguments[0].EndsWith("SelfTest.dll", StringComparison.Ordinal))
                {
                    tcs.TrySetResult(true);
                    return Task.FromResult((0, $"{DotNetSelfTestService.ExpectedOutputMarker}11.0.0\n", false));
                }

                return Task.FromResult((0, "OK", false));
            });

            var selfTest = new DotNetSelfTestService(
                new DotNetSelfTestOptions { TempRootDirectory = tempRoot },
                runner);

            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                GenerationId = "gen-selftest-click",
                BootConfig = new BootConfig(mode: MelodyBootMode.Dev, devChannelEnabled: false),
                PolicyFilePath = null,
                SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height),
                EnableLinuxInputDevices = false,
                SelfTestService = selfTest,
            });

            host.Initialize();

            DiagnosticRect selfTestRect = MelodySystemHost.GetSelfTestButtonRect(width, height);
            Assert.IsTrue(selfTestRect.Width > 0 && selfTestRect.Height > 0);

            int sx = selfTestRect.X + (selfTestRect.Width / 2);
            int sy = selfTestRect.Y + (selfTestRect.Height / 2);
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerMoveAbsolute, 0, KeyTransition.Release, KeyModifiers.None, null, sx, sy, 10));
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Press, KeyModifiers.None, null, sx, sy, 20));
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Release, KeyModifiers.None, null, sx, sy, 30));
            host.StepOnce();

            await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Allow status continuation to finish updating.
            for (int i = 0; i < 50 && !host.SelfTestStatus.StartsWith("PASS", StringComparison.Ordinal); i++)
            {
                await Task.Delay(10);
            }

            StringAssert.StartsWith(host.SelfTestStatus, "PASS");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void DemoAppLauncher_ResolvesInstalledAppViaMelodyAppManifest_AndSelfTestDetectsRuntimeOnlyImage()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-apps-resolve-").FullName;
        try
        {
            string demoDir = Path.Combine(tempRoot, "apps", DefaultPolicyFactory.DemoComponentId);
            Directory.CreateDirectory(demoDir);
            string demoDll = Path.Combine(demoDir, DefaultPolicyFactory.DemoEntryAssembly);
            File.WriteAllBytes(demoDll, [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(demoDir, "XenoAtom.Melody.DemoApp.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"XenoAtom.Melody.App","version":"0.1.0"}}}""");
            File.WriteAllText(Path.Combine(demoDir, "XenoAtom.Melody.DemoApp.deps.json"), "{}");
            var manifest = new MelodyAppManifest
            {
                Id = DefaultPolicyFactory.DemoComponentId,
                Version = "0.1.0",
                EntryAssembly = DefaultPolicyFactory.DemoEntryAssembly,
            };
            File.WriteAllText(Path.Combine(demoDir, MelodySharedFrameworkInfo.ManifestFileName), manifest.ToJson());

            var catalog = DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-apps");
            var launcher = new DemoAppLauncher(
                new CapabilityBroker(catalog),
                new ComponentSupervisor(),
                new XenoAtom.Melody.Graphics.Compositor.CompositorSurfaceTable(),
                new DemoAppLauncherOptions { AppsRootDirectory = Path.Combine(tempRoot, "apps") });

            Assert.AreEqual(demoDll, launcher.ResolveDemoAssemblyPath(out string? err));
            Assert.IsNull(err);

            // Runtime-only image and empty sdk/ directory must both return false; require dotnet.dll + MSBuild.dll!
            string runtimeOnlyDotnet = Path.Combine(tempRoot, "dotnet-runtime");
            Directory.CreateDirectory(Path.Combine(runtimeOnlyDotnet, "shared", "Microsoft.NETCore.App", "11.0.1"));
            Assert.IsFalse(DotNetSelfTestService.IsSdkInstalled(runtimeOnlyDotnet));

            string sdkVerDir = Path.Combine(runtimeOnlyDotnet, "sdk", "11.0.101");
            Directory.CreateDirectory(sdkVerDir);
            Assert.IsFalse(DotNetSelfTestService.IsSdkInstalled(runtimeOnlyDotnet), "Empty sdk/<ver> directory must not count as installed SDK.");

            File.WriteAllBytes(Path.Combine(sdkVerDir, "dotnet.dll"), [1]);
            File.WriteAllBytes(Path.Combine(sdkVerDir, "MSBuild.dll"), [1]);
            Assert.IsTrue(DotNetSelfTestService.IsSdkInstalled(runtimeOnlyDotnet));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void DemoAppLauncher_FailsClosedOnMissingMalformedOrMismatchedAppManifestAndRuntimeConfig()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-apps-failclosed-").FullName;
        try
        {
            string appsRoot = Path.Combine(tempRoot, "apps");
            string demoDir = Path.Combine(appsRoot, DefaultPolicyFactory.DemoComponentId);
            Directory.CreateDirectory(demoDir);
            string demoDll = Path.Combine(demoDir, DefaultPolicyFactory.DemoEntryAssembly);
            File.WriteAllBytes(demoDll, [0x4D, 0x5A]);
            File.WriteAllText(Path.Combine(demoDir, "XenoAtom.Melody.DemoApp.deps.json"), "{}");
            File.WriteAllText(Path.Combine(demoDir, "XenoAtom.Melody.DemoApp.runtimeconfig.json"),
                """{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"XenoAtom.Melody.App","version":"0.1.0"}}}""");

            var launcher = new DemoAppLauncher(
                new CapabilityBroker(DefaultPolicyFactory.CreateDefaultPolicyCatalog("gen-fc")),
                new ComponentSupervisor(),
                new XenoAtom.Melody.Graphics.Compositor.CompositorSurfaceTable(),
                new DemoAppLauncherOptions { AppsRootDirectory = appsRoot });

            // 1. Missing melody-app.json must fail closed (must NOT fall back to DLL).
            Assert.IsNull(launcher.ResolveDemoAssemblyPath(out string? missingErr));
            StringAssert.Contains(missingErr, "missing melody-app.json");

            // 2. Malformed melody-app.json must fail closed.
            File.WriteAllText(Path.Combine(demoDir, MelodySharedFrameworkInfo.ManifestFileName), "{not-json");
            Assert.IsNull(launcher.ResolveDemoAssemblyPath(out string? malformedErr));
            StringAssert.Contains(malformedErr, "INVALID APP PACKAGE");

            // 3. Mismatched framework version between melody-app.json and runtimeconfig.json must fail closed.
            var mismatchManifest = new MelodyAppManifest
            {
                Id = DefaultPolicyFactory.DemoComponentId,
                Version = "0.1.0",
                EntryAssembly = DefaultPolicyFactory.DemoEntryAssembly,
                FrameworkVersion = "9.9.9",
            };
            File.WriteAllText(Path.Combine(demoDir, MelodySharedFrameworkInfo.ManifestFileName), mismatchManifest.ToJson());
            Assert.IsNull(launcher.ResolveDemoAssemblyPath(out string? mismatchErr));
            StringAssert.Contains(mismatchErr, "disagrees");
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task RebuildRequest_RejectedCleanlyInPrebuiltDevAndStandardModes()
    {
        foreach (var mode in new[] { MelodyBootMode.Standard, MelodyBootMode.Dev })
        {
            const int width = 800;
            const int height = 600;
            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                GenerationId = "gen-no-rebuild-" + mode,
                BootConfig = new BootConfig(mode: mode, devChannelEnabled: true),
                PolicyFilePath = null,
                SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(width, height),
                EnableLinuxInputDevices = false,
                ExitOnRebuildRequest = true,
            });

            host.Initialize();

            // Clicking REBUILD button must be rejected cleanly without an end.
            DiagnosticRect rebuildRect = DiagnosticSurfaceCanvas.GetButtonRect(width, height, DiagnosticButtonId.Rebuild);
            int rx = rebuildRect.X + (rebuildRect.Width / 2);
            int ry = rebuildRect.Y + (rebuildRect.Height / 2);
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerMoveAbsolute, 0, KeyTransition.Release, KeyModifiers.None, null, rx, ry, 10));
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Press, KeyModifiers.None, null, rx, ry, 20));
            host.EnqueueInputEvent(new MelodyInputEvent(MelodyInputEventKind.PointerButton, UsKeyMap.BtnLeft, KeyTransition.Release, KeyModifiers.None, null, rx, ry, 30));
            host.StepOnce();
            Assert.IsFalse(host.ShutdownToken.IsCancellationRequested, $"Mode {mode} must not end on REBUILD click.");

            // Direct guest_rebuild RPC must also be rejected cleanly.
            var rpcResult = await host.HandleGuestRebuildAsync(null, restartAfterBuild: true, CancellationToken.None);
            Assert.IsFalse(rpcResult.Succeeded);
            StringAssert.Contains(rpcResult.Output, "melody.mode=selfhost");
        }
    }

    [TestMethod]
    public void ApplyBootEnvironment_KeepsEverythingElse()
    {
        BootConfig parsed = BootConfig.Parse("melody.name=kitchen melody.set=melody.time:servers=a melody.set=wrong melody.watchdog_sec=50 melody.test_crash=system-start,dev-1a2b3c4d " +
            "melody.recovery=1 efi_pstore.pstore_disable=1 melody.esp=01020304-0506-0708-090a-0b0c0d0e0f10 melody.copy=B,trial");

        BootConfig applied = MelodySystemHost.ApplyBootEnvironment(parsed, envDevChannel: "1", envBootMode: "dev");

        Assert.IsTrue(applied.DevChannelEnabled);
        Assert.AreEqual(MelodyBootMode.Dev, applied.Mode);
        Assert.IsFalse(parsed.DevChannelEnabled);
        Assert.AreEqual(MelodyBootMode.Standard, parsed.Mode);
        foreach (var property in typeof(BootConfig).GetProperties().Where(static property => property.Name is not (nameof(BootConfig.DevChannelEnabled) or nameof(BootConfig.Mode))))
        {
            Assert.AreEqual(property.GetValue(parsed), property.GetValue(applied), property.Name);
        }
    }

    [TestMethod]
    public void ApplyBootEnvironment_PreservesInstallFlagsAndDerivesPrebuiltFromMode()
    {
        var baseCfg = BootConfig.Parse("melody.install=/dev/vda melody.install_force=1 melody.mode=standard");
        Assert.IsTrue(baseCfg.Prebuilt);

        var applied = MelodySystemHost.ApplyBootEnvironment(baseCfg, envDevChannel: "1", envBootMode: "selfhost");
        Assert.AreEqual(MelodyBootMode.SelfHost, applied.Mode);
        Assert.IsFalse(applied.Prebuilt, "Switching to selfhost without explicit melody.prebuilt must derive Prebuilt=false.");
        Assert.IsTrue(applied.CanSelfHostRebuild);
        Assert.AreEqual("/dev/vda", applied.InstallTarget);
        Assert.IsTrue(applied.InstallForce);
        Assert.IsTrue(applied.DevChannelEnabled);
    }

    private sealed class FakeSelfTestRunner(
        Func<SelfTestProcessInvocation, CancellationToken, Task<(int ExitCode, string Output, bool TimedOut)>> handler)
        : ISelfTestProcessRunner
    {
        public Task<(int ExitCode, string Output, bool TimedOut)> RunAsync(
            SelfTestProcessInvocation invocation,
            CancellationToken cancellationToken = default) =>
            handler(invocation, cancellationToken);
    }

    private sealed class TrackingSwapchain(IDisplaySwapchain inner, Action? onDispose = null, bool failPresent = false, Action? onPresent = null) : IDisplaySwapchain
    {
        private int _disposed;
        private int _presentedFrames;

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public int PresentedFrames => Volatile.Read(ref _presentedFrames);

        public int Width => inner.Width;
        public int Height => inner.Height;
        public DrmPixelFormat PixelFormat => inner.PixelFormat;
        public DisplayBackendKind BackendKind => inner.BackendKind;
        public DisplayMetrics Metrics => inner.Metrics;
        public DisplayFrame AcquireFrame() => inner.AcquireFrame();
        public void UploadRgbaFrame(in DisplayFrame frame, ReadOnlySpan<byte> rgbaPixels, int srcStride) =>
            inner.UploadRgbaFrame(in frame, rgbaPixels, srcStride);
        public void ClearFrame(in DisplayFrame frame, float r, float g, float b, float a) =>
            inner.ClearFrame(in frame, r, g, b, a);
        public void PresentFrame(in DisplayFrame frame)
        {
            if (failPresent) throw new InvalidOperationException("first frame failed");
            inner.PresentFrame(in frame);
            Interlocked.Increment(ref _presentedFrames);
            onPresent?.Invoke();
        }

        public bool TryCopyLastFrameRgba(Span<byte> destinationRgba) => inner.TryCopyLastFrameRgba(destinationRgba);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                inner.Dispose();
                onDispose?.Invoke();
            }
        }
    }
}
