using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// Linux input subsystem event types (<c>EV_*</c>).
/// </summary>
public enum EvdevEventType : ushort
{
    /// <summary>Synchronization events (<c>EV_SYN</c>).</summary>
    Syn = 0x00,
    /// <summary>Keys and buttons (<c>EV_KEY</c>).</summary>
    Key = 0x01,
    /// <summary>Relative axes such as mice (<c>EV_REL</c>).</summary>
    Rel = 0x02,
    /// <summary>Absolute axes such as touchscreens/tablets (<c>EV_ABS</c>).</summary>
    Abs = 0x03,
    /// <summary>Miscellaneous events (<c>EV_MSC</c>).</summary>
    Msc = 0x04,
    /// <summary>Binary switches (<c>EV_SW</c>).</summary>
    Sw = 0x05,
    /// <summary>LEDs (<c>EV_LED</c>).</summary>
    Led = 0x11,
    /// <summary>Sound (<c>EV_SND</c>).</summary>
    Snd = 0x12,
    /// <summary>Auto-repeat settings (<c>EV_REP</c>).</summary>
    Rep = 0x14,
    /// <summary>Force feedback (<c>EV_FF</c>).</summary>
    Ff = 0x15,
}

/// <summary>
/// Linux kernel UAPI <c>struct input_event</c> (24 bytes on 64-bit <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct InputEvent
{
    /// <summary>Event timestamp seconds (<c>time.tv_sec</c>).</summary>
    public long Seconds;
    /// <summary>Event timestamp microseconds (<c>time.tv_usec</c>).</summary>
    public long Microseconds;
    /// <summary>Event type (<c>type</c>).</summary>
    public EvdevEventType Type;
    /// <summary>Event code (<c>code</c>).</summary>
    public ushort Code;
    /// <summary>Event value (<c>value</c>).</summary>
    public int Value;
}

/// <summary>
/// Linux kernel UAPI <c>struct input_absinfo</c> (24 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct EvdevAbsInfo
{
    /// <summary>Latest reported value (<c>value</c>).</summary>
    public int Value;
    /// <summary>Minimum value for axis (<c>minimum</c>).</summary>
    public int Minimum;
    /// <summary>Maximum value for axis (<c>maximum</c>).</summary>
    public int Maximum;
    /// <summary>Noise filter fuzz value (<c>fuzz</c>).</summary>
    public int Fuzz;
    /// <summary>Dead-zone flat value (<c>flat</c>).</summary>
    public int Flat;
    /// <summary>Axis resolution in units/mm or units/radian (<c>resolution</c>).</summary>
    public int Resolution;
}

/// <summary>
/// Linux kernel UAPI <c>struct input_id</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct EvdevInputId
{
    /// <summary>Bus type (<c>bustype</c>).</summary>
    public ushort BusType;
    /// <summary>Vendor ID (<c>vendor</c>).</summary>
    public ushort Vendor;
    /// <summary>Product ID (<c>product</c>).</summary>
    public ushort Product;
    /// <summary>Hardware version (<c>version</c>).</summary>
    public ushort Version;
}

/// <summary>
/// Typed Linux <c>evdev</c> (<c>/dev/input/event*</c>) ioctl constants and wrappers.
/// </summary>
public static unsafe class Evdev
{
    private const byte EvdevMagic = (byte)'E';

    /// <summary><c>EVIOCGVERSION</c> (<c>_IOR('E', 0x01, int)</c> = <c>0x80044501</c>).</summary>
    public static readonly uint EviocGVersion = LinuxIoctl.IoR<int>(EvdevMagic, 0x01);

    /// <summary><c>EVIOCGID</c> (<c>_IOR('E', 0x02, struct input_id)</c> = <c>0x80084502</c>).</summary>
    public static readonly uint EviocGId = LinuxIoctl.IoR<EvdevInputId>(EvdevMagic, 0x02);

    /// <summary><c>EVIOCGRAB</c> (<c>_IOW('E', 0x90, int)</c> = <c>0x40044590</c>).</summary>
    public static readonly uint EviocGrab = LinuxIoctl.IoW<int>(EvdevMagic, 0x90);

    /// <summary><c>EVIOCSCLOCKID</c> (<c>_IOW('E', 0xa0, int)</c> = <c>0x400445A0</c>).</summary>
    public static readonly uint EviocSClockId = LinuxIoctl.IoW<int>(EvdevMagic, 0xA0);

    /// <summary>Computes <c>EVIOCGNAME(len)</c>.</summary>
    public static uint EviocGName(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x06, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGPHYS(len)</c>.</summary>
    public static uint EviocGPhys(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x07, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGUNIQ(len)</c>.</summary>
    public static uint EviocGUniq(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x08, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGPROP(len)</c> for querying what kind of pointer the device is (<c>INPUT_PROP_*</c>).</summary>
    /// <exception cref="OverflowException">The buffer length is negative.</exception>
    public static uint EviocGProp(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x09, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGMTSLOTS(len)</c> for querying one value of each slot of a multitouch device.</summary>
    /// <exception cref="OverflowException">The buffer length is negative.</exception>
    public static uint EviocGMtSlots(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x0A, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGKEY(len)</c> for querying the keys and buttons that are down.</summary>
    /// <exception cref="OverflowException">The buffer length is negative.</exception>
    public static uint EviocGKey(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x18, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGLED(len)</c> for querying the lights that are on.</summary>
    /// <exception cref="OverflowException">The buffer length is negative.</exception>
    public static uint EviocGLed(int bufferLength) => LinuxIoctl.IoR(EvdevMagic, 0x19, checked((uint)bufferLength));

    /// <summary>Computes <c>EVIOCGBIT(ev, len)</c> for querying supported event bitmasks.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The event type exceeds EV_MAX or the buffer exceeds the ioctl size field.</exception>
    /// <exception cref="OverflowException">The buffer length is negative.</exception>
    public static uint EviocGBit(EvdevEventType eventType, int bufferLength)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)eventType, 0x1Fu);
        return LinuxIoctl.IoR(EvdevMagic, (byte)(0x20 + (uint)eventType), checked((uint)bufferLength));
    }

    /// <summary>Computes <c>EVIOCGABS(abs)</c> for querying absolute axis metadata (<c>abs</c> in <c>0..63</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The axis exceeds ABS_MAX.</exception>
    public static uint EviocGAbs(byte axis)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(axis, (byte)0x3F);
        return LinuxIoctl.IoR<EvdevAbsInfo>(EvdevMagic, (byte)(0x40 + axis));
    }

    /// <summary>Queries the evdev driver version (<c>EVIOCGVERSION</c>).</summary>
    public static LinuxResult<int> GetVersion(BorrowedFd fd)
    {
        var r = LinuxIoctl.InvokeRead(fd, EviocGVersion, out int ver);
        return r.IsError ? r.Error : LinuxResult<int>.Success(ver);
    }

    /// <summary>Queries the device bus/vendor/product/version identity (<c>EVIOCGID</c>).</summary>
    public static LinuxResult<EvdevInputId> GetInputId(BorrowedFd fd)
    {
        var r = LinuxIoctl.InvokeRead(fd, EviocGId, out EvdevInputId id);
        return r.IsError ? r.Error : LinuxResult<EvdevInputId>.Success(id);
    }

    /// <summary>Queries the device name into <paramref name="buffer"/> (<c>EVIOCGNAME</c>).</summary>
    /// <returns>Number of bytes written by the kernel (including trailing NUL), or an error.</returns>
    public static LinuxResult<int> GetName(BorrowedFd fd, Span<byte> buffer) => Fill(fd, EviocGName(buffer.Length), buffer);

    /// <summary>Queries supported event capability bitmask into <paramref name="buffer"/> (<c>EVIOCGBIT</c>).</summary>
    public static LinuxResult<int> GetEventBits(BorrowedFd fd, EvdevEventType eventType, Span<byte> buffer) => Fill(fd, EviocGBit(eventType, buffer.Length), buffer);

    /// <summary>Queries what kind of pointer the device is, as a bitmask of <c>INPUT_PROP_*</c>, into <paramref name="buffer"/> (<c>EVIOCGPROP</c>).</summary>
    /// <returns>Number of bytes written by the kernel, or an error.</returns>
    public static LinuxResult<int> GetProperties(BorrowedFd fd, Span<byte> buffer) => Fill(fd, EviocGProp(buffer.Length), buffer);

    /// <summary>
    /// Queries the keys and buttons that are down, as a bitmask of their codes, into <paramref name="buffer"/> (<c>EVIOCGKEY</c>).
    /// The kernel then drops the key events that wait in <paramref name="fd"/>, because the answer already contains them.
    /// </summary>
    /// <returns>Number of bytes written by the kernel, or an error.</returns>
    public static LinuxResult<int> GetKeyState(BorrowedFd fd, Span<byte> buffer) => Fill(fd, EviocGKey(buffer.Length), buffer);

    /// <summary>Queries the lights that are on, as a bitmask of <c>LED_*</c>, into <paramref name="buffer"/> (<c>EVIOCGLED</c>).</summary>
    /// <returns>Number of bytes written by the kernel, or an error.</returns>
    public static LinuxResult<int> GetLedState(BorrowedFd fd, Span<byte> buffer) => Fill(fd, EviocGLed(buffer.Length), buffer);

    /// <summary>Queries absolute axis parameters for <paramref name="axis"/> (<c>EVIOCGABS</c>).</summary>
    public static LinuxResult<EvdevAbsInfo> GetAbsInfo(BorrowedFd fd, byte axis)
    {
        var r = LinuxIoctl.InvokeRead(fd, EviocGAbs(axis), out EvdevAbsInfo info);
        return r.IsError ? r.Error : LinuxResult<EvdevAbsInfo>.Success(info);
    }

    /// <summary>
    /// Queries the value of <paramref name="axis"/> in each slot of a multitouch device (<c>EVIOCGMTSLOTS</c>). A slot that the device does not have keeps its element of <paramref name="values"/>.
    /// </summary>
    /// <param name="fd">The device.</param>
    /// <param name="axis">One of <c>ABS_MT_*</c>, except <c>ABS_MT_SLOT</c>, which <see cref="GetAbsInfo"/> gives.</param>
    /// <param name="values">Gets the values. The first one is that of slot 0.</param>
    /// <exception cref="ArgumentOutOfRangeException">There are more values than one request can have.</exception>
    public static LinuxResult GetSlots(BorrowedFd fd, byte axis, Span<int> values)
    {
        // struct input_mt_request_layout: the axis, and then the values.
        int[] request = new int[values.Length + 1];
        request[0] = axis;
        values.CopyTo(request.AsSpan(1));
        fixed (int* p = request)
        {
            LinuxResult<int> r = LinuxIoctl.Invoke(fd, EviocGMtSlots(request.Length * sizeof(int)), (nint)p);
            if (r.IsError) return r.Error;
        }

        request.AsSpan(1).CopyTo(values);
        return LinuxResult.Success;
    }

    /// <summary>Chooses the clock of the time in the events that <paramref name="fd"/> reads from now on (<c>EVIOCSCLOCKID</c>). Without this it is <see cref="ClockId.Realtime"/>.</summary>
    public static LinuxResult SetClock(BorrowedFd fd, ClockId clock) => LinuxIoctl.InvokeWrite(fd, EviocSClockId, (int)clock);

    /// <summary>Grabs or releases exclusive access to the evdev device (<c>EVIOCGRAB</c>).</summary>
    public static LinuxResult Grab(BorrowedFd fd, bool grab)
    {
        var r = LinuxIoctl.Invoke(fd, EviocGrab, grab ? 1 : 0);
        return r.IsError ? r.Error : LinuxResult.Success;
    }

    private static LinuxResult<int> Fill(BorrowedFd fd, uint request, Span<byte> buffer)
    {
        if (buffer.IsEmpty) return LinuxError.InvalidArgument;
        fixed (byte* p = buffer) return LinuxIoctl.Invoke(fd, request, (nint)p);
    }
}
