// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Bootstrap.Tests;

[TestClass]
public sealed class AddedFrameworksTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-frameworks-").FullName;

    private string Runtime => Path.Combine(_root, "runtime");

    private string Image => Path.Combine(_root, "image");

    private string Added => Path.Combine(_root, "added");

    [TestCleanup]
    public void Cleanup()
    {
        if (OperatingSystem.IsLinux()) _ = LinuxFs.Umount2(Encoding.UTF8.GetBytes(Runtime), UmountFlags.Detach);
        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public void Only_frameworks_that_the_image_does_not_have_are_added()
    {
        Assert.IsEmpty(AddedFrameworks.Find(Added, Image));
        Create("added/0.1.0-g1", "added/0.1.0-g2", "added/0.1.0-g3.tmp.1234", "image/0.1.0-g1");

        CollectionAssert.AreEqual(new[] { Path.Combine(Added, "0.1.0-g2") }, AddedFrameworks.Find(Added, Image));
    }

    [TestMethod]
    public void Frameworks_can_come_and_go()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || LinuxProcess.GetEuid() != 0) Assert.Inconclusive("Requires Linux and root.");
        Create("image/1.0", "runtime/1.0");
        var frameworks = new AddedFrameworks(Runtime, Image, Added);
        frameworks.Show();
        Assert.IsFalse(IsMount(), "Nothing was added.");

        Create("added/1.0", "added/1.1");
        frameworks.Show();
        Check("image", "added");

        // A deployment brings another one, and an older one is deleted.
        Create("added/1.2");
        Directory.Delete(Path.Combine(Added, "1.1"), recursive: true);
        frameworks.Show();
        Check("image", null, "added");

        Directory.Delete(Added, recursive: true);
        frameworks.Show();
        Check("image");

        // Where each version comes from, from 1.0 on.
        void Check(params string?[] origins)
        {
            var expected = new List<string>();
            for (int i = 0; i < origins.Length; i++)
            {
                if (origins[i] is not { } origin) continue;
                expected.Add($"1.{i}");
                Assert.AreEqual($"{origin}/1.{i}", File.ReadAllText(Path.Combine(Runtime, $"1.{i}", "origin")));
            }

            CollectionAssert.AreEquivalent(expected, Directory.GetFileSystemEntries(Runtime).Select(Path.GetFileName).ToArray());
            Assert.ThrowsExactly<IOException>(() => Directory.CreateDirectory(Path.Combine(Runtime, "2.0")), "It is read-only.");
            Assert.ThrowsExactly<IOException>(() => File.WriteAllText(Path.Combine(Runtime, "1.0", "new"), ""), "The image is read-only.");
        }
    }

    private bool IsMount() => File.ReadAllText("/proc/self/mountinfo").Contains($" {Runtime} ", StringComparison.Ordinal);

    private void Create(params string[] versions)
    {
        foreach (string version in versions)
        {
            Directory.CreateDirectory(Path.Combine(_root, version));
            File.WriteAllText(Path.Combine(_root, version, "origin"), version);
        }
    }
}
