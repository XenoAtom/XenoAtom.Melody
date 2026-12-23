// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class LinuxOnlyTests
{
    [TestMethod]
    public async Task Descriptors_CanBeClosedWhileTheyAreListed()
    {
        LinuxOnly.Require();
        using var enough = new CancellationTokenSource();
        Task others = Task.Run(() =>
        {
            while (!enough.IsCancellationRequested) File.OpenHandle("/dev/null").Dispose();
        }, CancellationToken.None);

        using (File.OpenHandle("/dev/zero"))
        {
            for (int i = 0; i < 1000; i++) Assert.IsTrue(LinuxOnly.GetDescriptors().Any(static descriptor => descriptor.EndsWith(" zero", StringComparison.Ordinal)));
        }
        await enough.CancelAsync();
        await others;
    }
}
