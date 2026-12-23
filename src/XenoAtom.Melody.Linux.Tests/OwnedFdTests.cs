namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class OwnedFdTests
{
    [TestMethod]
    public void AbandonedPin_DoesNotPermanentlyLeakSafeHandleReference()
    {
        int closes = 0;
        using var owner = OwnedFd.CreateForTesting(27, _ => { Interlocked.Increment(ref closes); return 0; });
        AbandonPin(owner);
        owner.Dispose();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.AreEqual(1, closes);
        GC.KeepAlive(owner);
    }

    [TestMethod]
    public void ClosesInBackground_DoesNotWaitForTheClose()
    {
        using var canClose = new ManualResetEventSlim();
        using var isClosed = new ManualResetEventSlim();
        var owner = OwnedFd.CreateForTesting(28, _ =>
        {
            canClose.Wait();
            isClosed.Set();
            return 0;
        });
        owner.ClosesInBackground = true;
        FdPin pin = owner.Pin();
        owner.Dispose();
        pin.Dispose();
        Assert.IsTrue(owner.IsClosed);
        Assert.IsFalse(isClosed.IsSet);
        canClose.Set();
        Assert.IsTrue(isClosed.Wait(TimeSpan.FromSeconds(30)));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AbandonPin(OwnedFd owner) => _ = owner.Pin();

    [TestMethod]
    public void CopiedLease_ReleasesOnlyOnce_AndInvalidatesEveryCopy()
    {
        int closes = 0;
        using var fd = OwnedFd.CreateForTesting(24, _ => { closes++; return 0; });
        var first = fd.Borrow();
        var copy = first;
        fd.Dispose();
        first.Dispose();
        copy.Dispose();
        Assert.AreEqual(1, closes);
        Assert.IsFalse(copy.IsActive);
    }

    [TestMethod]
    public void Detach_RejectsActiveLeasesAndPins_WithoutInvalidatingOwner()
    {
        using var fd = OwnedFd.CreateForTesting(25, _ => 0);
        var lease = fd.Borrow();
        Assert.ThrowsExactly<InvalidOperationException>(() => fd.Detach());
        lease.Dispose();
        var pin = fd.Pin();
        Assert.ThrowsExactly<InvalidOperationException>(() => fd.Detach());
        pin.Dispose();
        Assert.AreEqual(25, fd.Detach());
    }

    [TestMethod]
    public void DetachAndDispose_TransferOrCloseExactlyOnce()
    {
        for (int i = 0; i < 100; i++)
        {
            int closes = 0;
            int transferred = 0;
            var fd = OwnedFd.CreateForTesting(26, _ => { Interlocked.Increment(ref closes); return 0; });
            Parallel.Invoke(fd.Dispose, () =>
            {
                try
                {
                    Assert.AreEqual(26, fd.Detach());
                    Interlocked.Increment(ref transferred);
                }
                catch (ObjectDisposedException) { }
            });
            Assert.AreEqual(1, closes + transferred);
        }
    }

    [TestMethod]
    public void Dispose_ClosesExactlyOnce_AndPreventsFurtherBorrows()
    {
        int closeCount = 0;
        int closedFd = -1;

        var fd = OwnedFd.CreateForTesting(17, raw =>
        {
            Interlocked.Increment(ref closeCount);
            closedFd = raw;
            return 0;
        });

        using (var lease = fd.Borrow())
        {
            Assert.IsTrue(lease.IsActive);
            Assert.AreEqual(17, lease.RawFd);
            Assert.AreEqual(new BorrowedFd(17), lease.Fd);
        }

        Assert.AreEqual(0, closeCount);

        fd.Dispose();
        fd.Dispose(); // Idempotent double-dispose

        Assert.AreEqual(1, closeCount);
        Assert.AreEqual(17, closedFd);
        Assert.IsFalse(fd.TryBorrow(out _));
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = fd.Borrow());
    }

    [TestMethod]
    public void Dispose_WhileLeased_DefersCloseUntilLastLeaseReleased()
    {
        int closeCount = 0;
        var fd = OwnedFd.CreateForTesting(42, _ =>
        {
            Interlocked.Increment(ref closeCount);
            return 0;
        });

        var lease1 = fd.Borrow();
        var lease2 = fd.Borrow();

        // Dispose while two leases are active: must NOT close yet, but must reject new borrows.
        fd.Dispose();
        Assert.AreEqual(0, closeCount);
        Assert.IsFalse(fd.TryBorrow(out _));

        lease1.Dispose();
        lease1.Dispose(); // Double-dispose on lease must be a no-op
        Assert.AreEqual(0, closeCount);

        lease2.Dispose();
        Assert.AreEqual(1, closeCount);
    }

    [TestMethod]
    public void ConcurrentBorrowAndDispose_NeverClosesWhileActive_AndClosesExactlyOnce()
    {
        for (int iteration = 0; iteration < 32; iteration++)
        {
            int closeCount = 0;
            int activeLeases = 0;
            int closedWhileActive = 0;

            var fd = OwnedFd.CreateForTesting(100 + iteration, _ =>
            {
                if (Volatile.Read(ref activeLeases) > 0)
                {
                    Interlocked.Increment(ref closedWhileActive);
                }

                Interlocked.Increment(ref closeCount);
                return 0;
            });

            using var startGate = new ManualResetEventSlim(false);
            var tasks = new Task[8];
            for (int t = 0; t < tasks.Length; t++)
            {
                int worker = t;
                tasks[t] = Task.Run(() =>
                {
                    startGate.Wait();
                    if (worker == 0)
                    {
                        Thread.SpinWait(20);
                        fd.Dispose();
                        return;
                    }

                    for (int i = 0; i < 200; i++)
                    {
                        if (fd.TryBorrow(out var lease))
                        {
                            try
                            {
                                Interlocked.Increment(ref activeLeases);
                                Assert.AreEqual(100 + iteration, lease.RawFd);
                                Thread.SpinWait(5);
                            }
                            finally
                            {
                                Interlocked.Decrement(ref activeLeases);
                                lease.Dispose();
                            }
                        }
                    }
                });
            }

            startGate.Set();
            Task.WaitAll(tasks);

            Assert.AreEqual(0, closedWhileActive, "FD was closed while an active lease was held!");
            Assert.AreEqual(1, closeCount, "FD close callback must run exactly once.");
        }
    }

    [TestMethod]
    public void FdPin_KeepsOwnedFdAliveAcrossAsyncBoundaries()
    {
        int closeCount = 0;
        var fd = OwnedFd.CreateForTesting(55, _ =>
        {
            Interlocked.Increment(ref closeCount);
            return 0;
        });

        var pin = fd.Pin();
        fd.Dispose();
        Assert.AreEqual(0, closeCount);
        Assert.AreEqual(55, pin.RawFd);

        pin.Dispose();
        pin.Dispose();
        Assert.AreEqual(1, closeCount);
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = pin.Fd);
    }

    [TestMethod]
    public void Detach_ReleasesOwnershipWithoutClosing()
    {
        int closeCount = 0;
        var fd = OwnedFd.CreateForTesting(77, _ =>
        {
            Interlocked.Increment(ref closeCount);
            return 0;
        });

        int raw = fd.Detach();
        Assert.AreEqual(77, raw);
        fd.Dispose();
        Assert.AreEqual(0, closeCount);
    }
}
