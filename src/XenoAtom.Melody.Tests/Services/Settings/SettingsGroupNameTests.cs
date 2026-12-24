// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests;

/// <summary>Which groups a service can have.</summary>
[TestClass]
public sealed class SettingsGroupNameTests
{
    [TestMethod]
    [DataRow("sample.clock", "main")]
    [DataRow("sample.clock.display", "display")]
    [DataRow("sample.clock.big-display2", "big-display2")]
    [DataRow("sample.clock.main", null)]
    [DataRow("sample.clock.display.color", null)]
    [DataRow("sample.clock.", null)]
    [DataRow("sample.clock.Display", null)]
    [DataRow("sample.clock.2", null)]
    [DataRow("sample.clocks", null)]
    [DataRow("sample.clock-display", null)]
    [DataRow("sample.zone", null)]
    [DataRow("sample", null)]
    [DataRow("../clock", null)]
    [DataRow("", null)]
    [DataRow(null, null)]
    [DataRow("sample.clock.a234567890a234567890a234567890a234567890a234567890a234567890", null)]
    public void FindWord_NeedsTheIdOfTheServiceAndAtMostOneMoreWord(string? group, string? word) => Assert.AreEqual(word, SettingsGroupName.FindWord("sample.clock", group));
}
