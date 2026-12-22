// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Tests of a test without a folder: its class does not derive from <see cref="VmTest"/>, or QEMU is missing.
/// </summary>
[TestClass]
public sealed class VmTestFolderTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public void Find_ReturnsNullWithoutAFolder() => Assert.IsNull(VmTestFolder.Find(TestContext));

    [TestMethod]
    public async Task Start_OutsideAVmTestSaysWhatIsWrong()
    {
        var failure = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => MelodyVm.StartAsync(new()));
        Assert.Contains(nameof(VmTest), failure.Message);
    }
}
