// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Services;

[assembly: DevelopmentImage]
[assembly: Target("small", "test.one", "test.two", Required = ["test.two"])]
[assembly: Target("large", Includes = ["small"], IsDefault = true)]
[assembly: Grant("test.one", Uid = 990)]
[assembly: Grant("test.two", Uid = 991, Devices = ["input", "gpu:write"], KernelRights = [KernelRight.SetTime, KernelRight.ReadKernelLog], Programs = ["mke2fs", "mkfs.fat"], Contracts = ["melody.log/read"], Network = true,
    ListenPorts = [80, 7700], Secrets = true, CreateScopes = ["user"], MemoryMiB = 128, Processes = 0, CpuPercent = 50, OpenFiles = 100)]
[assembly: Setting("test.one", "servers", "a, b")]
[assembly: Setting("test.one", "servers", "")]
[assembly: TrustedOwner("XenoAtom", PermissionLevel.Restricted)]
[assembly: TrustedOwner("other", PermissionLevel.Normal)]
[assembly: PackageCertificate("0e5f")]
[assembly: ImageKey("MFkw")]

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>Reads the declarations above from the compiled assembly of these tests.</summary>
[TestClass]
public sealed class ImageDeclarationReaderTests
{
    private static readonly ImageDeclaration s_image = ImageDeclarationReader.Read(typeof(ImageDeclarationReaderTests).Assembly.Location);

    [TestMethod]
    public void Targets_AreRead()
    {
        Assert.HasCount(2, s_image.Targets);
        ImageTarget small = s_image.Targets.Single(static target => target.Name == "small"), large = s_image.Targets.Single(static target => target.Name == "large");
        CollectionAssert.AreEqual(new[] { "test.one", "test.two" }, small.Services);
        CollectionAssert.AreEqual(new[] { "test.two" }, small.Required);
        Assert.IsFalse(small.IsDefault);
        Assert.IsEmpty(large.Services);
        CollectionAssert.AreEqual(new[] { "small" }, large.Includes);
        Assert.IsTrue(large.IsDefault);
    }

    [TestMethod]
    public void Grants_AreRead()
    {
        ServiceRule one = s_image.Grants.Single(static grant => grant.Id == "test.one"), two = s_image.Grants.Single(static grant => grant.Id == "test.two");
        Assert.AreEqual(990, one.Uid);
        Assert.AreEqual(new ResourceLimits(), one.Limits);
        Assert.IsFalse(one.Network);
        Assert.IsFalse(one.Secrets);
        Assert.IsEmpty(one.Contracts);

        Assert.AreEqual(991, two.Uid);
        Assert.AreEqual("image", two.Signer);
        CollectionAssert.AreEqual(new[] { "input", "gpu:write" }, two.Devices);
        CollectionAssert.AreEqual(new[] { KernelRight.SetTime, KernelRight.ReadKernelLog }, two.KernelRights);
        CollectionAssert.AreEqual(new[] { "mke2fs", "mkfs.fat" }, two.Programs);
        CollectionAssert.AreEqual(new[] { "melody.log/read" }, two.Contracts);
        Assert.IsTrue(two.Network);
        Assert.IsTrue(two.Secrets);
        CollectionAssert.AreEqual(new[] { 80, 7700 }, two.ListenPorts);
        CollectionAssert.AreEqual(new[] { "user" }, two.CreateScopes);
        Assert.AreEqual(new ResourceLimits { MemoryMiB = 128, Processes = 0, CpuPercent = 50, OpenFiles = 100 }, two.Limits, "The 0 is a mistake that the check of the grant has to see.");
    }

    [TestMethod]
    public void DevelopmentImage_IsRead() => Assert.IsTrue(s_image.IsDevelopment);

    [TestMethod]
    public void Settings_AreReadInTheirOrder() => CollectionAssert.AreEqual(new ImageSetting[] { new("test.one", "servers", "a, b"), new("test.one", "servers", "") }, s_image.Settings);

    [TestMethod]
    public void Trust_IsRead()
    {
        CollectionAssert.AreEqual(new TrustedOwner[] { new("XenoAtom", PermissionLevel.Restricted), new("other", PermissionLevel.Normal) }, s_image.Trust.Owners);
        CollectionAssert.AreEqual(new[] { "0e5f" }, s_image.Trust.Certificates);
        CollectionAssert.AreEqual(new[] { "MFkw" }, s_image.Trust.ImageKeys);
    }

    [TestMethod]
    public void AssemblyWithoutDeclarations_IsEmpty()
    {
        ImageDeclaration image = ImageDeclarationReader.Read(typeof(ServiceManifest).Assembly.Location);
        Assert.IsEmpty(image.Targets);
        Assert.IsEmpty(image.Grants);
        Assert.IsFalse(image.IsDevelopment);
        Assert.IsEmpty(image.Settings);
        Assert.IsEmpty(image.Trust.Owners);
    }
}
