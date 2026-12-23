// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class ModuleOptionsTests
{
    [TestMethod]
    [DataRow("usbcore.autosuspend=-1", "usbcore", "autosuspend=-1")]
    [DataRow("console=ttyS0 quiet snd-hda-intel.power_save=0\n", "snd_hda_intel", "power_save=0", DisplayName = "A hyphen is an underscore")]
    [DataRow("snd_hda_intel.power_save=0", "/lib/modules/7.3.0/kernel/sound/pci/hda/snd-hda-intel.ko.gz", "power_save=0", DisplayName = "The file of a module")]
    [DataRow("a.x=1 b.y=2 a.z a.x=3", "a", "x=1 z x=3", DisplayName = "In their order, also without a value")]
    [DataRow("a.x=\"one two\" b.y=2", "a", "x=\"one two\"")]
    [DataRow("\"a.x=one two\" b.y=2", "a", "\"x=one two\"")]
    [DataRow("a.some-option=1.5", "a", "some-option=1.5", DisplayName = "Only the name of the module changes")]
    [DataRow("a.x= b.y=2", "a", "x=")]
    [DataRow("root=a.x=1 a. .x a.=1 a -- a.y=1", "a", "", DisplayName = "None of these is an option")]
    [DataRow("a.x=1", "b", "")]
    [DataRow("", "a", "")]
    [DataRow("\"", "a", "")]
    public void ModuleGetsItsOptions(string commandLine, string module, string expected) => Assert.AreEqual(expected, ModuleOptions.Parse(commandLine).Get(module));
}
