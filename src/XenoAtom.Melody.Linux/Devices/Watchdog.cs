// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Devices;

/// <summary>
/// The hardware timer that resets the machine when nobody feeds it in time: <c>/dev/watchdog0</c>. It runs from
/// <see cref="Open"/> to <see cref="Stop"/>, and the end of the process does not stop it.
/// </summary>
public sealed class Watchdog : IDisposable
{
    /// <summary>The device of the first watchdog of a machine.</summary>
    public const string DefaultPath = "/dev/watchdog0";

    // linux/watchdog.h
    private const byte Magic = (byte)'W';
    private const int CardReset = 0x20;
    private static readonly uint GetSupport = LinuxIoctl.IoR<WatchdogInfo>(Magic, 0);
    private static readonly uint GetBootStatus = LinuxIoctl.IoR<int>(Magic, 2);
    private static readonly uint KeepAlive = LinuxIoctl.IoR<int>(Magic, 5);
    private static readonly uint SetTimeoutRequest = LinuxIoctl.IoWR<int>(Magic, 6);

    private readonly OwnedFd _device;

    private Watchdog(OwnedFd device)
    {
        _device = device;
        using FdLease lease = device.Borrow();
        Identity = LinuxIoctl.InvokeRead(lease.Fd, GetSupport, out WatchdogInfo info).IsSuccess ? info.GetIdentity() : "unknown";
        HasResetMachine = LinuxIoctl.InvokeRead(lease.Fd, GetBootStatus, out int status).IsSuccess && (status & CardReset) != 0;
    }

    /// <summary>Gets the name that the driver gives to the hardware.</summary>
    public string Identity { get; }

    /// <summary>Gets whether this watchdog is the reason of the last reset. Not every driver knows it.</summary>
    public bool HasResetMachine { get; }

    /// <summary>
    /// Opens a watchdog and starts it, with the time of its driver.
    /// </summary>
    /// <param name="path">The path of the device.</param>
    /// <returns>The watchdog, <see cref="LinuxError.NoSuchFileOrDirectory"/> when the machine has none or its driver is not loaded, or <see cref="LinuxError.Busy"/> when it is open already.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty.</exception>
    public static LinuxResult<Watchdog> Open(string path = DefaultPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec);
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        return opened.TryGetValue(out OwnedFd? device) ? LinuxResult<Watchdog>.Success(new Watchdog(device)) : opened.Error;
    }

    /// <summary>
    /// Changes how long the watchdog waits for <see cref="Feed"/>, and feeds it. Some hardware resets the machine only at the end of a
    /// second period.
    /// </summary>
    /// <param name="timeout">The time, in whole seconds.</param>
    /// <returns>The time that the hardware uses, or <see cref="LinuxError.InvalidArgument"/> when it does not support this one.</returns>
    public LinuxResult<TimeSpan> SetTimeout(TimeSpan timeout)
    {
        double seconds = timeout.TotalSeconds;
        if (seconds is < 1 or > int.MaxValue) return LinuxError.InvalidArgument;
        int value = (int)seconds;
        using FdLease lease = _device.Borrow();
        LinuxResult set = LinuxIoctl.InvokeReadWrite(lease.Fd, SetTimeoutRequest, ref value);
        return set.IsError ? set.Error : LinuxResult<TimeSpan>.Success(TimeSpan.FromSeconds(value));
    }

    /// <summary>
    /// Starts the time again.
    /// </summary>
    /// <returns>The result of the driver.</returns>
    public LinuxResult Feed()
    {
        using FdLease lease = _device.Borrow();
        return LinuxIoctl.InvokeRead(lease.Fd, KeepAlive, out int _);
    }

    /// <summary>
    /// Stops the watchdog and closes it.
    /// </summary>
    /// <returns>Success, or an error when it goes on and needs <see cref="Feed"/> as before.</returns>
    public LinuxResult Stop()
    {
        // The driver stops at the end of the descriptor when this letter was the last thing written.
        using (FdLease lease = _device.Borrow())
        {
            LinuxResult<int> written = LinuxIO.Write(lease.Fd, "V"u8);
            if (written.IsError) return written.Error;
        }

        Dispose();
        return LinuxResult.Success;
    }

    /// <summary>
    /// Closes the device without stopping the watchdog: it resets the machine at the end of its time.
    /// </summary>
    public void Dispose() => _device.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WatchdogInfo
    {
        public uint Options;
        public uint FirmwareVersion;
        public fixed byte Identity[32];

        public readonly string GetIdentity()
        {
            fixed (byte* identity = Identity)
            {
                var name = new ReadOnlySpan<byte>(identity, 32);
                int end = name.IndexOf((byte)0);
                return Encoding.ASCII.GetString(end < 0 ? name : name[..end]);
            }
        }
    }
}
