// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Base class of the tests that start a virtual machine.
/// </summary>
/// <remarks>
/// The tests are inconclusive without QEMU. A test that fails leaves the console and the last screen of its machines in
/// <c>out/vm-tests/tests/&lt;class&gt;.&lt;test&gt;/</c>, and shows them with its result.
/// </remarks>
[TestCategory("VM")]
public abstract class VmTest
{
    /// <summary>
    /// Gets or sets the context of the test.
    /// </summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Creates the folder of the test.
    /// </summary>
    [TestInitialize]
    public void BeginVmTest()
    {
        if (VmRun.WhyUnavailable() is { } reason) Assert.Inconclusive(reason);
        VmTestFolder.Create(TestContext);
    }

    /// <summary>
    /// Ends the machines of the test, and keeps what explains a failure.
    /// </summary>
    [TestCleanup]
    public async Task EndVmTestAsync()
    {
        if (VmTestFolder.Find(TestContext) is { } folder) await folder.EndAsync();
    }
}
