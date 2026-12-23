// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

/// <summary>What the classes of devices show besides the devices. <see cref="ServiceSandboxTests"/> checks what a service can do with it.</summary>
[TestClass]
public sealed class DeviceClassTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public void Gpus_AreFoundWithTheirPciDevice()
    {
        string root = Directory.CreateTempSubdirectory("melody-gpus").FullName;
        try
        {
            Assert.IsEmpty(DeviceClass.FindGpus(root));
            AddNode("pci0000:00/0000:00:01.0/virtio0", "renderD128");
            AddNode("pci0000:00/0000:00:1c.0/0000:03:00.0", "renderD129");
            AddNode("pci0000:00/0000:00:1c.0/0000:03:00.0", "card1");
            AddNode("platform/simple-framebuffer.0", "card0");
            string[] found = DeviceClass.FindGpus(root);
            CollectionAssert.AreEquivalent(new[] { $"{root}/devices/pci0000:00/0000:00:01.0", $"{root}/devices/pci0000:00/0000:00:1c.0/0000:03:00.0" }, found);
        }
        finally { Directory.Delete(root, recursive: true); }

        void AddNode(string device, string name)
        {
            Directory.CreateDirectory($"{root}/devices/{device}/drm/{name}");
            Directory.CreateDirectory($"{root}/class/drm");
            Directory.CreateSymbolicLink($"{root}/class/drm/{name}", $"../../devices/{device}/drm/{name}");
        }
    }
}
