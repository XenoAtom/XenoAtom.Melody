// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService.Tests;

[TestClass]
public sealed class EventStreamTests
{
    private readonly EventStream _events = new();

    [TestMethod]
    public void SlowReader_GetsAnErrorInsteadOfALoss_AndBeginsAgain()
    {
        EventQueue slow = _events.AddReader(), fast = _events.AddReader();
        for (int i = 0; i < EventQueue.MaxWaiting; i++)
        {
            Send(i);
            Assert.AreEqual(i, Take(fast));
        }

        Assert.AreEqual(0, Take(slow));
        Send(EventQueue.MaxWaiting);
        Assert.AreEqual(EventQueue.MaxWaiting, slow.Count, "So many can wait.");

        for (int i = 0; i < 10; i++) Send(-1);
        Assert.AreEqual(0, slow.Count, "Nothing waits for a reader that is lost.");
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, Assert.ThrowsExactly<JsonRpcException>(() => slow.TryTake(out _)).Code);

        Assert.AreEqual(EventQueue.MaxWaiting, Take(fast));
        EventQueue again = _events.AddReader();
        Send(5);
        Assert.AreEqual(5, Take(again));
    }

    [TestMethod]
    public void Movements_NeverEndAStream()
    {
        EventQueue reader = _events.AddReader();
        for (int i = 0; i < 10 * EventQueue.MaxWaiting; i++) _events.Send(new InputEvent(1, Moved: new PointerMovement(1, 0)));
        Assert.IsTrue(reader.TryTake(out InputEvent? moved));
        Assert.AreEqual(10 * EventQueue.MaxWaiting, moved.Moved!.X);
        Assert.IsFalse(reader.TryTake(out _));
    }

    [TestMethod]
    public Task Readers_HaveALimit_AndLeaveTheirPlace() => RunOnLoopAsync(async () =>
    {
        using var cancellation = new CancellationTokenSource();
        await using IAsyncEnumerator<InputEvent> first = _events.ReadAsync(cancellation.Token).GetAsyncEnumerator();
        ValueTask<bool> next = first.MoveNextAsync();
        for (int i = 1; i < EventStream.MaxReaders; i++) _events.AddReader();
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, Assert.ThrowsExactly<JsonRpcException>(() => _events.AddReader()).Code);

        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await next);
        _events.AddReader();
    });

    [TestMethod]
    public Task Calls_WaitForRoom_UntilAReaderReads_OrIsTooSlow() => RunOnLoopAsync(async () =>
    {
        await _events.WaitForRoomAsync(CancellationToken.None); // Nobody reads.
        await using IAsyncEnumerator<InputEvent> reader = _events.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
        ValueTask<bool> next = reader.MoveNextAsync();
        for (int i = 0; i < EventStream.MaxWaitingForCalls; i++) Send(i);
        Task waiting = _events.WaitForRoomAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);
        Assert.IsTrue(await next);
        await waiting.WaitAsync(EventReader.Timeout);

        for (int i = 0; i < 10; i++) Send(i);
        waiting = _events.WaitForRoomAsync(CancellationToken.None);
        Assert.IsFalse(waiting.IsCompleted);
        for (int i = 0; i < EventQueue.MaxWaiting; i++) Send(i);
        await waiting.WaitAsync(EventReader.Timeout);
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, (await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await reader.MoveNextAsync())).Code);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => _events.WaitForRoomAsync(cancelled.Token));
    });

    private void Send(int code) => _events.Send(new InputEvent(1, Key: new KeyEvent("", code, true, false, KeyModifiers.None, null)));

    private static int Take(EventQueue reader) => reader.TryTake(out InputEvent? value) ? value.Key!.Code : throw new AssertFailedException("No event waits.");

    /// <summary>The stream belongs to one thread, as in the service.</summary>
    private static async Task RunOnLoopAsync(Func<Task> test)
    {
        ServiceLoop loop = ServiceLoop.Start("test");
        try
        {
            await loop.InvokeAsync(test).WaitAsync(EventReader.Timeout);
        }
        finally
        {
            loop.Stop();
            await loop.Ended;
        }
    }
}
