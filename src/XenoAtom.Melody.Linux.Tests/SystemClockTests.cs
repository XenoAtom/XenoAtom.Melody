using System.Diagnostics;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Time;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>The clock of the kernel. Each test puts it back.</summary>
[TestClass]
[DoNotParallelize]
public sealed class SystemClockTests
{
    private static readonly TimeSpan s_tolerance = TimeSpan.FromMilliseconds(500);

    private DateTimeOffset _start;
    private long _startTimestamp;
    private bool _isChanged;

    [TestInitialize]
    public void Initialize()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        _start = DateTimeOffset.UtcNow;
        _startTimestamp = Stopwatch.GetTimestamp();

        // It changes nothing that matters, and tells whether this process may set the clock.
        LinuxResult result = SystemClock.Set(_start);
        if (result.Error == LinuxError.OperationNotPermitted) Assert.Inconclusive("Needs CAP_SYS_TIME.");
        result.ThrowIfError("clock_settime");
        _isChanged = true;
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (_isChanged) SystemClock.Set(Now).ThrowIfError("clock_settime");
    }

    /// <summary>Gets the time as if the test had not changed it.</summary>
    private DateTimeOffset Now => _start + Stopwatch.GetElapsedTime(_startTimestamp);

    [TestMethod]
    [DataRow(-10 * 365)]
    [DataRow(1)]
    [DataRow(20 * 365)]
    public void Set_JumpsToTheTime(int days)
    {
        DateTimeOffset time = Now.AddDays(days);
        SystemClock.Set(time).ThrowIfError("clock_settime");
        TimeSpan difference = DateTimeOffset.UtcNow - time;
        Assert.IsTrue(difference >= TimeSpan.Zero && difference < s_tolerance, $"{difference}");
        Assert.IsTrue(Read().Status.HasFlag(TimexStatus.Unsynchronized));
    }

    [TestMethod]
    [DataRow(1969)]
    [DataRow(9999)]
    public void Set_RefusesWhatTheKernelCannotHave(int year)
    {
        Assert.AreEqual(LinuxError.InvalidArgument, SystemClock.Set(new DateTimeOffset(year, 6, 1, 0, 0, 0, TimeSpan.Zero)).Error);
        Assert.IsTrue((DateTimeOffset.UtcNow - Now).Duration() < s_tolerance);
    }

    [TestMethod]
    [DataRow(100)]
    [DataRow(-100)]
    public void Adjust_CorrectsSlowlyAndTellsThatTheClockIsRight(int milliseconds)
    {
        SystemClock.Adjust(TimeSpan.FromMilliseconds(milliseconds), TimeSpan.FromMilliseconds(20)).ThrowIfError("adjtimex");
        KernelTimex state = Read();

        // What is left of the offset has the same sign, and only a little is corrected in the first moment.
        Assert.IsTrue(Math.Abs(state.Offset - milliseconds * 1_000_000L) < 10_000_000, $"{state.Offset}");
        Assert.IsTrue((DateTimeOffset.UtcNow - Now).Duration() < TimeSpan.FromMilliseconds(50));
        Assert.AreEqual(TimexStatus.Pll | TimexStatus.Nanoseconds, state.Status);
        Assert.AreEqual(4, state.Constant);

        // It grows by half a millisecond each second.
        Assert.IsTrue(state.MaxError is >= 20_000 and < 25_000, $"{state.MaxError}");
        Assert.AreEqual(20_000, state.EstimatedError);

        // Nothing goes on after the test.
        SystemClock.Adjust(TimeSpan.Zero, TimeSpan.Zero).ThrowIfError("adjtimex");
        Assert.AreEqual(0, Read().Offset);
    }

    [TestMethod]
    public void Adjust_UsesHalfASecondOfALongOffset()
    {
        SystemClock.Adjust(TimeSpan.MaxValue, TimeSpan.MaxValue).ThrowIfError("adjtimex");
        KernelTimex state = Read();
        Assert.IsTrue(state.Offset is > 480_000_000 and <= 500_000_000, $"{state.Offset}");
        SystemClock.Adjust(TimeSpan.Zero, TimeSpan.Zero).ThrowIfError("adjtimex");
    }

    private static unsafe KernelTimex Read()
    {
        KernelTimex state = default;
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.AdjTimex, (nint)(&state))).ThrowIfError("adjtimex");
        Assert.IsTrue(state.Time.Seconds > 0);
        return state;
    }
}
