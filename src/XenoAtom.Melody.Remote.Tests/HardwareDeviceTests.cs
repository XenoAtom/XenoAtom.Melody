// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The hardware shared by the command and the report on the stick.</summary>
[TestClass]
public sealed class HardwareDeviceTests
{
    [TestMethod]
    [DataRow("cdc_ether", null)]
    [DataRow(null, "no driver in this image")]
    public void LinuxUsbGadget_IsNotHiddenWithTheRootHubs(string? driver, string? problem)
    {
        const string gadget = "/devices/usb1/1-1";
        DeviceEntry[] devices =
        [
            new("/devices/usb1", "usb", "USB 1 root hub", "usb:1d6b:0001", "usb", null),
            new("/devices/usb2", "usb", "USB 2 root hub", "usb:1d6b:0002", "usb", null),
            new("/devices/usb3", "usb", "USB 3 root hub", "usb:1d6b:0003", "usb", null),
            // Linux's g_multi uses the same vendor as its root hubs, but is a device on another computer.
            new(gadget, "usb", "Multifunction Composite Gadget", "usb:1d6b:0104", "usb", null),
            new(gadget + "/1-1:1.0", "usb", null, null, driver, null) { Problem = problem },
        ];

        HardwareDevice[] hardware = HardwareDevice.From(devices);
        Assert.HasCount(1, hardware, "Only the root hubs should be hidden, not the Linux USB gadget.");
        Assert.AreEqual(("1d6b:0104", problem), (hardware[0].Id, hardware[0].Problem));
        Assert.AreSequenceEqual(driver is null ? [] : new[] { driver }, hardware[0].Drivers);
        Assert.StartsWith(problem is null ? "  1d6b:0104" : "! 1d6b:0104", HardwareDevice.Format(hardware));
    }
}
