using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Time;

/// <summary>
/// What <see cref="KernelTimex"/> changes (<c>ADJ_*</c>).
/// </summary>
[Flags]
public enum TimexModes : uint
{
    /// <summary>Nothing: only read. It needs no capability.</summary>
    None = 0,
    /// <summary><see cref="KernelTimex.Offset"/> (<c>ADJ_OFFSET</c>).</summary>
    Offset = 0x0001,
    /// <summary><see cref="KernelTimex.MaxError"/> (<c>ADJ_MAXERROR</c>).</summary>
    MaxError = 0x0004,
    /// <summary><see cref="KernelTimex.EstimatedError"/> (<c>ADJ_ESTERROR</c>).</summary>
    EstimatedError = 0x0008,
    /// <summary><see cref="KernelTimex.Status"/> (<c>ADJ_STATUS</c>).</summary>
    Status = 0x0010,
    /// <summary><see cref="KernelTimex.Constant"/> (<c>ADJ_TIMECONST</c>).</summary>
    TimeConstant = 0x0020,
    /// <summary>The offset is in nanoseconds from now on (<c>ADJ_NANO</c>).</summary>
    Nanoseconds = 0x2000,
}

/// <summary>
/// The state of the clock in the kernel (<c>STA_*</c>).
/// </summary>
[Flags]
public enum TimexStatus : int
{
    /// <summary>No flag.</summary>
    None = 0,
    /// <summary>The offset is corrected step by step (<c>STA_PLL</c>).</summary>
    Pll = 0x0001,
    /// <summary>Nobody has told the kernel that the clock is right (<c>STA_UNSYNC</c>). It is set at the boot and each time the clock is set.</summary>
    Unsynchronized = 0x0040,
    /// <summary>The offset is in nanoseconds (<c>STA_NANO</c>). Read only.</summary>
    Nanoseconds = 0x2000,
}

/// <summary>
/// Linux kernel UAPI <c>struct __kernel_timex</c> (208 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 208)]
public struct KernelTimex
{
    /// <summary>What to change (<c>modes</c>).</summary>
    public TimexModes Modes;
    /// <summary>What to add to the clock, in nanoseconds or microseconds (<c>offset</c>).</summary>
    public long Offset;
    /// <summary>The correction of the speed (<c>freq</c>).</summary>
    public long Frequency;
    /// <summary>The largest possible error in microseconds (<c>maxerror</c>).</summary>
    public long MaxError;
    /// <summary>The estimated error in microseconds (<c>esterror</c>).</summary>
    public long EstimatedError;
    /// <summary>The state (<c>status</c>).</summary>
    public TimexStatus Status;
    /// <summary>How slowly an offset is corrected (<c>constant</c>).</summary>
    public long Constant;
    /// <summary>The precision of the clock in microseconds (<c>precision</c>). Read only.</summary>
    public long Precision;
    /// <summary>The largest correction of the speed (<c>tolerance</c>). Read only.</summary>
    public long Tolerance;
    /// <summary>The time, with nanoseconds or microseconds (<c>time</c>). Read only.</summary>
    public KernelTimespec Time;
    /// <summary>The microseconds between two ticks (<c>tick</c>).</summary>
    public long Tick;

    // The rest, up to 208 bytes, is about a pulse per second and the difference to TAI. Nobody here uses it.
}

/// <summary>
/// Sets the clock of the machine. Both methods need <c>CAP_SYS_TIME</c>.
/// </summary>
public static unsafe class SystemClock
{
    /// <summary>With this value, the kernel corrects a 64th of what is left of the offset each second: about two thirds in the first minute.</summary>
    private const int TimeConstant = 4;

    /// <summary>Sets the clock at once via <c>clock_settime(2)</c>. The kernel then takes the clock for wrong until <see cref="Adjust"/>.</summary>
    /// <param name="time">The time. The kernel refuses one before 1970, and one that is centuries away.</param>
    /// <returns>Success, or the error of the kernel.</returns>
    public static LinuxResult Set(DateTimeOffset time)
    {
        KernelTimespec value = ToTimespec(time);
        return LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.ClockSetTime, (int)ClockId.Realtime, (nint)(&value)));
    }

    /// <summary>
    /// Corrects a small offset via <c>adjtimex(2)</c>: the clock runs a little faster or slower, and never jumps. It also tells the kernel that the clock is right,
    /// which then writes it to the hardware clock from time to time.
    /// </summary>
    /// <param name="offset">What to add to the clock. The kernel uses at most half a second of it. Zero only tells that the clock is right.</param>
    /// <param name="maxError">How wrong the clock can be after the correction. The kernel lets it grow with the time, and takes the clock for wrong at 16 seconds.</param>
    /// <returns>Success, or the error of the kernel.</returns>
    public static LinuxResult Adjust(TimeSpan offset, TimeSpan maxError)
    {
        KernelTimex value = CreateAdjustment(offset, maxError);

        // A positive result is the state of the clock, and not an error.
        return LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.AdjTimex, (nint)(&value)));
    }

    private static KernelTimespec ToTimespec(DateTimeOffset time)
    {
        // Rounded down also before 1970, so that the nanoseconds are never negative.
        long ticks = time.UtcTicks - DateTimeOffset.UnixEpoch.Ticks;
        long seconds = Math.DivRem(ticks, TimeSpan.TicksPerSecond, out long rest);
        if (rest < 0)
        {
            seconds--;
            rest += TimeSpan.TicksPerSecond;
        }
        return new KernelTimespec { Seconds = seconds, Nanoseconds = rest * TimeSpan.NanosecondsPerTick };
    }

    private static KernelTimex CreateAdjustment(TimeSpan offset, TimeSpan maxError)
    {
        long error = Math.Max(maxError.Ticks, 0) / TimeSpan.TicksPerMicrosecond;
        return new KernelTimex
        {
            Modes = TimexModes.Status | TimexModes.Nanoseconds | TimexModes.Offset | TimexModes.TimeConstant | TimexModes.MaxError | TimexModes.EstimatedError,
            Status = TimexStatus.Pll | TimexStatus.Nanoseconds,

            // Half a second is the limit of the kernel. Without it, a long time in nanoseconds would not fit.
            Offset = Math.Clamp(offset.Ticks, -TimeSpan.TicksPerSecond / 2, TimeSpan.TicksPerSecond / 2) * TimeSpan.NanosecondsPerTick,
            Constant = TimeConstant,
            MaxError = error,
            EstimatedError = error,
        };
    }
}
