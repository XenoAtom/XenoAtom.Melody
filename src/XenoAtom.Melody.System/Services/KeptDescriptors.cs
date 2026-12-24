// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The descriptors that a service keeps over a crash, with <see cref="IMelodySystem.KeepAsync"/>. Its next process gets them again, also when it is another version or has other settings. After a stop, or when it is not started again, they are closed.
/// </summary>
/// <remarks>Everything runs on the loop of the manager.</remarks>
/// <param name="canOutliveDevelopment">Tells which descriptors of a process for development a normal one can get too. By default, <see cref="IsDeviceOrMemory"/>.</param>
internal sealed class KeptDescriptors(Func<OwnedFd, bool>? canOutliveDevelopment = null) : IDisposable
{
    /// <summary>How many descriptors a process can get, with those that System opens for its kernel rights. They are all in one message.</summary>
    internal const int MaxOfService = 16;

    // Sorted, so that a service gets them in the same order each time.
    private readonly Dictionary<string, SortedList<string, Kept>> _services = [];
    private readonly Func<OwnedFd, bool> _canOutliveDevelopment = canOutliveDevelopment ?? IsDeviceOrMemory;

    private readonly record struct Kept(OwnedFd Descriptor, bool IsOfDevelopment);

    /// <summary>Keeps a descriptor.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="reserved">The names of the descriptors that System opens for each process of the service.</param>
    /// <param name="name">The name. It can be any text. The previous descriptor with this name is closed.</param>
    /// <param name="descriptor">The descriptor, which belongs to this object from now on, also when this method fails.</param>
    /// <param name="isDevelopment">Whether the process was started for development.</param>
    /// <exception cref="JsonRpcException">The name is not valid, or the service keeps too many.</exception>
    internal void Keep(string service, string[] reserved, string name, OwnedFd descriptor, bool isDevelopment = false)
    {
        try
        {
            if (!ServiceName.IsWord(name)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The name of a descriptor is one word: it starts with a letter from a to z, and has only these letters, digits and hyphens.");
            if (reserved.Contains(name)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"System opens '{name}' for each process. The service cannot replace it.");
            if (!_services.TryGetValue(service, out SortedList<string, Kept>? kept)) _services.Add(service, kept = new SortedList<string, Kept>(StringComparer.Ordinal));
            if (!kept.ContainsKey(name) && kept.Count + reserved.Length >= MaxOfService) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"A process can get at most {MaxOfService} descriptors.");
            if (kept.Remove(name, out Kept previous)) previous.Descriptor.Dispose();
            kept.Add(name, new Kept(descriptor, isDevelopment));
        }
        catch
        {
            descriptor.Dispose();
            throw;
        }
    }

    /// <summary>Gets what a service keeps. The descriptors still belong to this object.</summary>
    internal NamedDescriptor[] Get(string service) => _services.TryGetValue(service, out SortedList<string, Kept>? kept) ? [.. kept.Select(static item => new NamedDescriptor(item.Key, item.Value.Descriptor))] : [];

    /// <summary>Gets what the next process of a service gets. For a normal start, it first closes what only development can open, such as a socket that listens, or a file in the folder for diagnostics.
    /// Otherwise, an installed service would go on with it.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="isDevelopment">Whether the process starts for development.</param>
    /// <returns>The descriptors. They still belong to this object.</returns>
    internal NamedDescriptor[] GetForStart(string service, bool isDevelopment)
    {
        if (!isDevelopment && _services.TryGetValue(service, out SortedList<string, Kept>? kept))
        {
            foreach ((string name, Kept item) in kept.ToArray())
            {
                if (!item.IsOfDevelopment || _canOutliveDevelopment(item.Descriptor)) continue;
                kept.Remove(name);
                item.Descriptor.Dispose();
            }
        }
        return Get(service);
    }

    /// <summary>Gets whether a descriptor is a device or a file in memory (<c>memfd_create</c>). Development opens neither of them, so a service has them only by its rights. The picture stays on the screen with them.</summary>
    /// <exception cref="LinuxException">There is no memory for a file.</exception>
    internal static bool IsDeviceOrMemory(OwnedFd descriptor)
    {
        if (!TryGetFile(descriptor, out StatxBuffer file)) return false;
        if (file.IsCharDevice) return true;
        if (!file.IsRegularFile) return false;

        // The kernel has one file system for all of these files, and nobody can mount it.
        using OwnedFd memory = MemFd.Create("melody-compare"u8).ThrowIfError("create a file in memory");
        return TryGetFile(memory, out StatxBuffer own) && (own.DevMajor, own.DevMinor) == (file.DevMajor, file.DevMinor);

        static bool TryGetFile(OwnedFd descriptor, out StatxBuffer file)
        {
            using FdLease lease = descriptor.Borrow();
            return LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out file).IsSuccess;
        }
    }

    /// <summary>Closes from now on what no process will get any more.</summary>
    /// <param name="manager">The services.</param>
    /// <param name="gate">Opens at the end of each change that replaces a service.</param>
    /// <param name="isReplaced">Tells whether a change stops a service only for a moment. What changes services has to follow the manager already.</param>
    internal void Follow(ServiceManager manager, ChangeGate gate, Func<string, bool> isReplaced)
    {
        manager.Changed += Update;
        gate.Opened += Update;

        void Update() => CloseUnused(manager.List(), isReplaced);
    }

    /// <summary>Closes what the services keep that are gone, or that do not run and will not start by themselves.</summary>
    /// <param name="services">The state of all services.</param>
    /// <param name="isReplaced">Tells whether another version of a service comes, or the one from before, or the same one with other settings.</param>
    internal void CloseUnused(ServiceStatus[] services, Func<string, bool> isReplaced)
    {
        foreach ((string id, SortedList<string, Kept> kept) in _services)
        {
            if (Array.Exists(services, service => service.Id == id && service.State is not (ServiceState.Stopped or ServiceState.Failed)) || isReplaced(id)) continue;
            _services.Remove(id);
            Close(kept);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (SortedList<string, Kept> kept in _services.Values) Close(kept);
        _services.Clear();
    }

    private static void Close(SortedList<string, Kept> kept)
    {
        foreach (Kept item in kept.Values) item.Descriptor.Dispose();
    }
}
