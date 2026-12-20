// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Packaging;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Builder.Substrate;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class CacheCliAndPackagingAuditTests
{
    [TestMethod]
    public async Task Cache_FailedDownloadsAreNotPublishedAndTemporaryFilesAreRemoved()
    {
        var root = Path.Combine(Path.GetTempPath(), "melody-cache-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var handler = new StaticResponseHandler("incorrect"u8.ToArray());
            using var http = new HttpClient(handler);
            var cache = new ArtifactCache(root, false, http);
            const string url = "https://example.invalid/a.bin";
            var digest = Convert.ToHexStringLower(SHA256.HashData("expected"u8));
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => cache.EnsureArtifactAsync(url, digest));
            Assert.AreEqual(0, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => cache.EnsureArtifactAsync("http://example.invalid/a", digest));
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => cache.EnsureArtifactAsync(url, null));
            Assert.AreEqual(1, handler.Requests);
            var offline = new ArtifactCache(root, true, http);
            await Assert.ThrowsExactlyAsync<OfflineCacheMissException>(() => offline.EnsureArtifactAsync(url, digest));
            Assert.AreEqual(1, handler.Requests);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [TestMethod]
    public void Lock_NullSectionsMalformedJsonAndBadDigestAreReported()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var path = Path.Combine(root, "lock.json");
            File.WriteAllText(path, "{not json");
            Assert.ThrowsExactly<InvalidDataException>(() => SubstrateLockManager.Load(path));
            File.WriteAllText(path, """{"alpine":null,"dotNetSdk":null,"zigToolchain":null}""");
            Assert.IsFalse(SubstrateLockManager.Verify(SubstrateLockManager.Load(path)).IsValid);
            var manifest = CreateManifest();
            manifest.ZigToolchain["win-x64"].Sha256 = "../invalid";
            Assert.IsFalse(SubstrateLockManager.Verify(manifest, new ArtifactCache(root, true)).IsValid);
        });
    }

    [TestMethod]
    public async Task Lock_UpdateDoesNotReplaceExistingToolchainPinsOnMismatch()
    {
        var manifest = CreateManifest();
        manifest.Alpine.Architectures.Clear();
        var original = manifest.DotNetSdk["linux-musl-x64"].Sha256;
        using var handler = new StaticResponseHandler("changed upstream content"u8.ToArray());
        using var http = new HttpClient(handler);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
            SubstrateLockManager.UpdateAsync(manifest, http, includeToolchains: true));
        Assert.AreEqual(original, manifest.DotNetSdk["linux-musl-x64"].Sha256);
        manifest.Alpine.MirrorBaseUrl = "http://example.invalid";
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => SubstrateLockManager.UpdateAsync(manifest, http));
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    public void Packer_ExcludesNestedNugetConfigAndHostSolutionReferences()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var source = Path.Combine(root, "source");
            Directory.CreateDirectory(Path.Combine(source, "Guest"));
            File.WriteAllText(Path.Combine(source, "Guest", "NuGet.Config"), "untrusted configuration");
            File.WriteAllText(Path.Combine(source, "Guest", "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(source, "test.slnx"),
                """<Solution><Project Path="Guest/Guest.csproj"/><Project Path="XenoAtom.Melody.Builder/XenoAtom.Melody.Builder.csproj"/></Solution>""");
            File.WriteAllText(Path.Combine(source, "Directory.Build.props"),
                """<Project><!-- Melody.GuestBuild.props is mentioned only in a comment --></Project>""");
            var output = Path.Combine(root, "out");
            GuestSourcePacker.Pack(new GuestSourcePackOptions { SourceRootDirectory = source, OutputMelodyDirectory = output });
            Assert.IsFalse(File.Exists(Path.Combine(output, "src", "Guest", "NuGet.Config")));
            var solution = File.ReadAllText(Path.Combine(output, "src", "test.slnx"));
            Assert.IsFalse(solution.Contains("XenoAtom.Melody.Builder", StringComparison.Ordinal));
            Assert.IsTrue(solution.Contains("Guest/Guest.csproj", StringComparison.Ordinal));
            var props = System.Xml.Linq.XDocument.Load(Path.Combine(output, "src", "Directory.Build.props"));
            Assert.IsNotNull(props.Root!.Element("Import"));
            var nested = System.Xml.Linq.XDocument.Load(Path.Combine(output, "src", "Guest", "Directory.Build.props"));
            Assert.AreEqual("$(MSBuildThisFileDirectory)../Melody.GuestBuild.props", (string?)nested.Root!.Element("Import")!.Attribute("Project"));
            Assert.ThrowsExactly<ArgumentException>(() => GuestSourcePacker.GenerateOfflineNuGetConfig("https://example.invalid/feed"));
            Assert.ThrowsExactly<IOException>(() => GuestSourcePacker.Pack(new GuestSourcePackOptions
            { SourceRootDirectory = source, OutputMelodyDirectory = output }));
        });
    }

    [TestMethod]
    public void Packer_DoesNotFollowSourceSymlinksOrPublishPartialOutput()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var source = Path.Combine(root, "source");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(root, "outside.txt"), "not source");
            File.CreateSymbolicLink(Path.Combine(source, "linked.txt"), "../outside.txt");
            var output = Path.Combine(root, "out");
            Assert.ThrowsExactly<InvalidDataException>(() => GuestSourcePacker.Pack(new GuestSourcePackOptions
            { SourceRootDirectory = source, OutputMelodyDirectory = output }));
            Assert.IsFalse(Directory.Exists(output));
            Assert.AreEqual(0, Directory.GetDirectories(root, "out.tmp.*").Length);
        });
    }

    [TestMethod]
    public void Qemu_DisposingAnUnstartedRunnerDoesNotDeleteOtherState()
    {
        AuditRegressionTests.WithDirectory(root =>
        {
            var socket = Path.Combine(root, "keep.sock");
            File.WriteAllText(socket, "owned elsewhere");
            var plan = new QemuLaunchPlan("unused", [], "tcg", root, socket, socket, null, Path.Combine(root, "log"));
            using (var runner = new QemuRunner(plan)) { }
            Assert.IsTrue(File.Exists(socket));
        });
    }

    [TestMethod]
    public void Native_RejectsLinkerOptionInjectionAndNormalizesSourcePaths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => NativeShimBuilder.BuildCompileArguments(
            ["source.c"], ".", "out.so", TargetArchitecture.X64, "lib.so,-z,execstack"));
        var args = NativeShimBuilder.BuildCompileArguments(["-source.c"], ".", "out.so", TargetArchitecture.Arm64);
        CollectionAssert.Contains(args.ToArray(), Path.GetFullPath("-source.c"));
    }

    [TestMethod]
    public async Task Native_CancellationBeforeBuildDoesNotCreateOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), "melody-native-audit-" + Guid.NewGuid().ToString("N"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => NativeShimBuilder.BuildAsync(new NativeShimBuildOptions
        {
            SourceDirectory = root,
            OutputFilePath = Path.Combine(root, "lib.so"),
        }, cancelled.Token));
        Assert.IsFalse(Directory.Exists(root));
    }

    [TestMethod]
    public async Task Cli_ReportsMissingInputsAndBadOptionsWithoutUnhandledExceptions()
    {
        Assert.AreEqual(1, await Program.Main(["--lock", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"), "verify-lock"]));
        Assert.AreNotEqual(0, await Program.Main(["--arch", "invalid", "run", "--dry-run"]));
        Assert.AreEqual(1, await Program.Main(["pack", "--init", Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".elf")]));
        Assert.AreEqual(1, await Program.Main(["run", "--dry-run", "--disk", "unused.img"]));
        Assert.AreEqual(0, await Program.Main(["--arch", "arm64", "run", "--dry-run", "--kernel", "vmlinuz", "--accel", "tcg"]));
        var malformedLock = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(malformedLock, """{"alpine":null}""");
            Assert.AreEqual(1, await Program.Main(["--lock", malformedLock, "lock"]));
            Assert.AreEqual(1, await Program.Main(["--lock", malformedLock, "lock", "--update"]));
        }
        finally { File.Delete(malformedLock); }
    }

    [TestMethod]
    public async Task Cli_OfflineBuildUsesSelectedKernelAndModulesAndFailsClosureAudit()
    {
        var root = Path.Combine(Path.GetTempPath(), "melody-cli-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cache = new ArtifactCache(Path.Combine(root, "cache"), true);
            var manifest = CreateManifest();
            var arch = manifest.Alpine.Architectures["x86_64"];
            using var package = AuditRegressionTests.Archive(FileEntry("lib/placeholder", "not ELF"u8.ToArray()));
            arch.Packages[0].Sha256 = Convert.ToHexStringLower(SHA256.HashData(package.ToArray()));
            cache.PutVerifiedBytes(arch.Packages[0].Url, package.ToArray(), arch.Packages[0].Sha256);
            var flavor = arch.KernelFlavors["linux-virt"];
            flavor.BootModules = ["driver"];
            using var kernel = AuditRegressionTests.Archive(
                FileEntry("boot/vmlinuz-virt", "KERNEL"u8.ToArray()),
                FileEntry("lib/modules/6.1/modules.dep", "kernel/driver.ko:\n"u8.ToArray()),
                FileEntry("lib/modules/6.1/kernel/driver.ko", AuditRegressionTests.Elf()));
            flavor.Sha256 = Convert.ToHexStringLower(SHA256.HashData(kernel.ToArray()));
            cache.PutVerifiedBytes(flavor.Url, kernel.ToArray(), flavor.Sha256);
            var lockPath = Path.Combine(root, "substrate.lock.json");
            SubstrateLockManager.Save(lockPath, manifest);
            var init = Path.Combine(root, "init");
            File.WriteAllBytes(init, AuditRegressionTests.Elf());
            var output = Path.Combine(root, "out");
            string[] Args() => ["--offline", "--lock", lockPath, "--cache", cache.RootDirectory,
                "build", "--skip-shim", "--init", init, "--out", output];
            Assert.AreEqual(0, await Program.Main(Args()));
            Assert.AreEqual("KERNEL", File.ReadAllText(Path.Combine(output, "vmlinuz")));
            using (var raw = File.OpenRead(Path.Combine(output, "initramfs.cpio.gz")))
            using (var gzip = new GZipStream(raw, CompressionMode.Decompress))
            using (var reader = new CpioReader(gzip))
            {
                var found = false;
                while (reader.TryGetNextEntry(out var entry))
                {
                    if (entry.Name == "lib/modules/6.1/kernel/driver.ko") found = true;
                    entry.DataStream?.CopyTo(Stream.Null);
                }
                Assert.IsTrue(found);
            }
            Directory.Delete(output, true);
            File.WriteAllBytes(init, AuditRegressionTests.Elf(["missing.so"]));
            Assert.AreEqual(1, await Program.Main(Args()));
            Assert.IsFalse(File.Exists(Path.Combine(output, "initramfs.cpio.gz")));
        }
        finally { Directory.Delete(root, true); }
    }

    private static PaxTarEntry FileEntry(string path, byte[] bytes)
        => new(TarEntryType.RegularFile, path) { DataStream = new MemoryStream(bytes) };

    private static SubstrateLockManifest CreateManifest()
    {
        var digest = new string('1', 64);
        var artifact = new LockedArtifact { Version = "1", Url = "https://example.invalid/tool", Sha256 = digest };
        return new SubstrateLockManifest
        {
            Alpine = new AlpineSubstrateLock
            {
                DefaultKernelFlavor = "linux-virt",
                Architectures = new()
                {
                    ["x86_64"] = new AlpineArchitectureLock
                    {
                        Repositories = [new AlpineRepositoryLock { Name = "main", IndexUrl = "https://example.invalid/index", IndexSha256 = digest }],
                        KernelFlavors = new()
                        {
                            ["linux-virt"] = new AlpineKernelFlavorLock { PackageName = "linux-virt", Version = "1", Url = "https://example.invalid/kernel", Sha256 = digest },
                        },
                        Packages = [new LockedApkPackage { Name = "sample", Version = "1", Url = "https://example.invalid/sample", Sha256 = digest }],
                    },
                },
            },
            DotNetSdk = new() { ["linux-musl-x64"] = artifact },
            ZigToolchain = new() { ["win-x64"] = artifact },
        };
    }

    private sealed class StaticResponseHandler(byte[] payload) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload), RequestMessage = request });
        }
    }
}
