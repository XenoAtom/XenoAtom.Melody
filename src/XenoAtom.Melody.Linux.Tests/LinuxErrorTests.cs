namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class LinuxErrorTests
{
    [TestMethod]
    public void IsErrorReturn_ClassifiesKernelErrorRangeAccurately()
    {
        // Exact Linux kernel error range is [-4095..-1]
        Assert.IsTrue(LinuxError.IsErrorReturn(-1));
        Assert.IsTrue(LinuxError.IsErrorReturn(-2));
        Assert.IsTrue(LinuxError.IsErrorReturn(-22));
        Assert.IsTrue(LinuxError.IsErrorReturn(-4095));

        // Boundaries outside [-4095..-1] MUST NOT be misclassified as errors
        Assert.IsFalse(LinuxError.IsErrorReturn(0));
        Assert.IsFalse(LinuxError.IsErrorReturn(1));
        Assert.IsFalse(LinuxError.IsErrorReturn(4095));
        Assert.IsFalse(LinuxError.IsErrorReturn(-4096));
        Assert.IsFalse(LinuxError.IsErrorReturn(nint.MinValue));

        // High-bit valid virtual addresses returned by mmap on 64-bit Linux
        Assert.IsFalse(LinuxError.IsErrorReturn(unchecked((nint)0x8000_0000_0000_0000UL)));
        Assert.IsFalse(LinuxError.IsErrorReturn(unchecked((nint)0xFFFF_8000_0000_0000UL)));
        Assert.IsFalse(LinuxError.IsErrorReturn(unchecked((nint)0xFFFF_FFFF_FFFF_E000UL)));
        Assert.IsFalse(LinuxError.IsErrorReturn(unchecked((nint)0xFFFF_FFFF_FFFF_F000UL))); // -4096
        Assert.IsTrue(LinuxError.IsErrorReturn(unchecked((nint)0xFFFF_FFFF_FFFF_F001UL)));  // -4095
    }

    [TestMethod]
    public void TryGetError_DecodesErrno()
    {
        Assert.IsTrue(LinuxError.TryGetError(-2, out var err));
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, err);
        Assert.AreEqual("ENOENT", err.Name);

        Assert.IsTrue(LinuxError.TryGetError(-4095, out var maxErr));
        Assert.AreEqual(4095, maxErr.Code);

        Assert.IsFalse(LinuxError.TryGetError(-4096, out var notErr));
        Assert.AreEqual(LinuxError.None, notErr);
    }

    [TestMethod]
    public void LinuxResult_SemanticsAndThrowing()
    {
        var ok = LinuxResult.FromRaw(0);
        Assert.IsTrue(ok.IsSuccess);
        Assert.IsFalse(ok.IsError);
        Assert.AreEqual(LinuxError.None, ok.Error);
        ok.ThrowIfError("noop");

        var fail = LinuxResult.FromRaw(-LinuxError.PermissionDenied.Code);
        Assert.IsFalse(fail.IsSuccess);
        Assert.IsTrue(fail.IsError);
        Assert.AreEqual(LinuxError.PermissionDenied, fail.Error);

        var ex = Assert.ThrowsExactly<LinuxException>(() => fail.ThrowIfError("openat2"));
        Assert.AreEqual(LinuxError.PermissionDenied, ex.Error);
        Assert.AreEqual("openat2", ex.Operation);
        StringAssert.Contains(ex.Message, "EACCES");
    }

    [TestMethod]
    public void LinuxResultGeneric_ValueAndFailure()
    {
        LinuxResult<int> ok = LinuxResult<int>.Success(42);
        Assert.IsTrue(ok.IsSuccess);
        Assert.AreEqual(42, ok.Value);
        Assert.IsTrue(ok.TryGetValue(out int v));
        Assert.AreEqual(42, v);
        Assert.AreEqual(42, ok.ThrowIfError());

        LinuxResult<int> err = LinuxError.BadFileDescriptor;
        Assert.IsTrue(err.IsError);
        Assert.AreEqual(LinuxError.BadFileDescriptor, err.Error);
        Assert.IsFalse(err.TryGetValue(out _));
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = err.Value);
        var ex = Assert.ThrowsExactly<LinuxException>(() => _ = err.ThrowIfError("read"));
        Assert.AreEqual(LinuxError.BadFileDescriptor, ex.Error);
    }
}
