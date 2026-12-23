// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Native;
using XenoAtom.Melody.Builder.Packaging;
using XenoAtom.Melody.Builder.Substrate;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class GuestSourcePackerAndCacheTests
{
    [TestMethod]
    public void GuestSourcePacker_GeneratesOfflineNuGetConfigMinVerSkipPropsAndCopiesPackages()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "melody-pack-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var fakeSrc = Path.Combine(tempRoot, "repo-src");
            var fakeNupkgDir = Path.Combine(tempRoot, "nuget-cache");
            var outMelody = Path.Combine(tempRoot, "out-melody");

            Directory.CreateDirectory(Path.Combine(fakeSrc, "XenoAtom.Melody"));
            Directory.CreateDirectory(Path.Combine(fakeSrc, "XenoAtom.Melody", "bin", "Release"));
            Directory.CreateDirectory(Path.Combine(fakeSrc, "XenoAtom.Melody.Builder"));
            Directory.CreateDirectory(fakeNupkgDir);

            File.WriteAllText(Path.Combine(fakeSrc, "Directory.Build.props"), "<Project>\n  <PropertyGroup><Nullable>enable</Nullable></PropertyGroup>\n</Project>\n");
            File.WriteAllText(Path.Combine(fakeSrc, "XenoAtom.Melody", "Class1.cs"), "namespace XenoAtom.Melody; public sealed class Class1 {}");
            File.WriteAllText(Path.Combine(fakeSrc, "XenoAtom.Melody", "bin", "Release", "ignore.dll"), "ignored");
            File.WriteAllText(Path.Combine(fakeSrc, "XenoAtom.Melody.Builder", "Program.cs"), "host only");

            var nupkgBytes = "PK\x03\x04FAKE_NUPKG_CONTENT"u8.ToArray();
            File.WriteAllBytes(Path.Combine(fakeNupkgDir, "XenoAtom.Logging.1.3.0.nupkg"), nupkgBytes);

            var options = new GuestSourcePackOptions
            {
                SourceRootDirectory = fakeSrc,
                OutputMelodyDirectory = outMelody,
                RecordedVersion = "0.2.0-melody.42",
                GuestPackagesPath = "/melody/packages",
            };
            options.LocalPackageSourceDirectories.Add(fakeNupkgDir);

            var manifest = GuestSourcePacker.Pack(options);

            Assert.AreEqual("0.2.0-melody.42", manifest.RecordedVersion);
            Assert.IsTrue(manifest.SourceFiles.Contains("XenoAtom.Melody/Class1.cs"));
            Assert.IsFalse(manifest.SourceFiles.Any(f => f.Contains("bin/", StringComparison.Ordinal)));
            Assert.IsFalse(manifest.SourceFiles.Any(f => f.Contains("XenoAtom.Melody.Builder", StringComparison.Ordinal)));

            // Verify offline NuGet.Config
            var nugetConfig = File.ReadAllText(Path.Combine(outMelody, "src", "NuGet.Config"));
            Assert.IsTrue(nugetConfig.Contains("<clear />", StringComparison.Ordinal));
            Assert.IsTrue(nugetConfig.Contains("value=\"/melody/packages\"", StringComparison.Ordinal));

            // Verify MinVerSkip=true and recorded version in Melody.GuestBuild.props
            var guestProps = File.ReadAllText(Path.Combine(outMelody, "src", "Melody.GuestBuild.props"));
            Assert.IsTrue(guestProps.Contains("<MinVerSkip>true</MinVerSkip>", StringComparison.Ordinal));
            Assert.IsTrue(guestProps.Contains("<Version>0.2.0-melody.42</Version>", StringComparison.Ordinal));
            Assert.IsTrue(guestProps.Contains("<NuGetAudit>false</NuGetAudit>", StringComparison.Ordinal));

            // Verify Directory.Build.props imports Melody.GuestBuild.props
            var dirProps = File.ReadAllText(Path.Combine(outMelody, "src", "Directory.Build.props"));
            Assert.IsTrue(dirProps.Contains("Melody.GuestBuild.props", StringComparison.Ordinal));

            // Verify locked .nupkg copied
            Assert.AreEqual(1, manifest.Packages.Count);
            Assert.AreEqual("XenoAtom.Logging.1.3.0.nupkg", manifest.Packages[0].FileName);
            Assert.IsTrue(File.Exists(Path.Combine(outMelody, "packages", "XenoAtom.Logging.1.3.0.nupkg")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task ArtifactCache_OfflineMode_FailsOnCacheMissAndVerifiesCachedFiles()
    {
        var tempCache = Path.Combine(Path.GetTempPath(), "melody-cache-test-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var payload = "PINNED_SUBSTRATE_BLOB"u8.ToArray();
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
            const string url = "https://example.invalid/substrate/blob.tar.gz";

            var offlineCache = new ArtifactCache(tempCache, offline: true);

            // Unpinned download must always be rejected
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                offlineCache.EnsureArtifactAsync(url, expectedSha256: null, expectedSha512: null));

            // Missing file in offline mode throws OfflineCacheMissException
            await Assert.ThrowsExactlyAsync<OfflineCacheMissException>(() =>
                offlineCache.EnsureArtifactAsync(url, expectedSha256: sha256));

            // Populate cache and verify offline hit succeeds
            var storedPath = offlineCache.PutVerifiedBytes(url, payload, sha256);
            var hitPath = await offlineCache.EnsureArtifactAsync(url, expectedSha256: sha256);
            Assert.AreEqual(storedPath, hitPath);

            // Corrupt cached file -> offline mode rejects it cleanly
            File.WriteAllBytes(storedPath, "CORRUPTED"u8.ToArray());
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() =>
                offlineCache.EnsureArtifactAsync(url, expectedSha256: sha256));
        }
        finally
        {
            if (Directory.Exists(tempCache))
            {
                Directory.Delete(tempCache, recursive: true);
            }
        }
    }

    [TestMethod]
    public void NativeShimBuilder_BuildCompileArguments_SetsFreestandingAndNoExecStackFlags()
    {
        var args = NativeShimBuilder.BuildCompileArguments(
            ["shim.c", "syscall_x64.S"],
            "/src/native/xenoatom_melody_linux",
            "/out/libxenoatom_melody_linux.so",
            TargetArchitecture.X64);

        Assert.AreEqual("cc", args[0]);
        CollectionAssert.Contains(args.ToArray(), "x86_64-linux-musl");
        CollectionAssert.Contains(args.ToArray(), "-nostdlib");
        CollectionAssert.Contains(args.ToArray(), "-ffreestanding");
        CollectionAssert.Contains(args.ToArray(), "-fPIC");
        CollectionAssert.Contains(args.ToArray(), "-shared");
        CollectionAssert.Contains(args.ToArray(), "-Wl,-z,noexecstack");
        CollectionAssert.Contains(args.ToArray(), "-Wl,--no-undefined");

        var armArgs = NativeShimBuilder.BuildCompileArguments(
            ["shim.c"],
            "/src/native/xenoatom_melody_linux",
            "/out/libxenoatom_melody_linux.so",
            TargetArchitecture.Arm64);
        CollectionAssert.Contains(armArgs.ToArray(), "aarch64-linux-musl");
    }

    [TestMethod]
    public void SubstrateLockManager_VerifiesRepoLockfileAndRejectsUnpinnedEntries()
    {
        var repoLockPath = FindRepoLockFile();
        var manifest = SubstrateLockManager.Load(repoLockPath);
        var result = SubstrateLockManager.Verify(manifest);
        Assert.IsTrue(result.IsValid, string.Join(Environment.NewLine, result.Errors));
        foreach (var flavor in manifest.Alpine.Architectures.Values.SelectMany(static architecture => architecture.KernelFlavors.Values))
            CollectionAssert.AreEqual(InitramfsFeatureCatalog.DefaultFeatures.ToArray(), flavor.Features.ToArray(), flavor.PackageName);

        // Corrupt a hash to all-zeros -> verify must fail
        var originalHash = manifest.ZigToolchain["win-x64"].Sha256;
        manifest.ZigToolchain["win-x64"].Sha256 = new string('0', 64);
        var invalidResult = SubstrateLockManager.Verify(manifest);
        Assert.IsFalse(invalidResult.IsValid);
        manifest.ZigToolchain["win-x64"].Sha256 = originalHash;
    }

    private static string FindRepoLockFile()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, "substrate.lock.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            var parent = Path.GetDirectoryName(dir);
            if (parent == dir)
            {
                break;
            }

            dir = parent;
        }

        throw new FileNotFoundException("Could not locate substrate.lock.json in parent directories.");
    }
}
