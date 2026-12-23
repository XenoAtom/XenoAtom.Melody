// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

[TestClass]
public sealed class VmSlotsTests
{
    [TestMethod]
    public async Task LongTest_GetsAPlaceBeforeTheOthers()
    {
        var slots = new VmSlots(1);
        await slots.WaitAsync(isLongTest: false, CancellationToken.None);
        var other = slots.WaitAsync(isLongTest: false, CancellationToken.None);
        var longTest = slots.WaitAsync(isLongTest: true, CancellationToken.None);

        slots.Release();
        await longTest;
        Assert.IsFalse(other.IsCompleted);
        slots.Release();
        await other;
    }

    [TestMethod]
    public async Task WaitThatIsCanceled_TakesNoPlace()
    {
        var slots = new VmSlots(1);
        await slots.WaitAsync(isLongTest: false, CancellationToken.None);
        using var source = new CancellationTokenSource();
        var canceled = slots.WaitAsync(isLongTest: true, source.Token);
        var next = slots.WaitAsync(isLongTest: false, CancellationToken.None);
        source.Cancel();
        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => canceled);

        slots.Release();
        await next;
        slots.Release();
        var free = slots.WaitAsync(isLongTest: false, CancellationToken.None);
        Assert.IsTrue(free.IsCompletedSuccessfully);
        await free;
    }
}
