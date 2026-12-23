// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The descriptors that a service keeps over a crash, with <see cref="IMelodySystem.KeepAsync"/>. Its next process gets them again, also when it is another version. After a stop, or when it is not started again, they are closed.
/// </summary>
/// <remarks>Everything runs on the loop of the manager.</remarks>
internal sealed class KeptDescriptors : IDisposable
{
    /// <summary>How many descriptors a process can get, with those that System opens for its kernel rights. They are all in one message.</summary>
    internal const int MaxOfService = 16;

    // Sorted, so that a service gets them in the same order each time.
    private readonly Dictionary<string, SortedList<string, OwnedFd>> _services = [];

    /// <summary>Keeps a descriptor.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="reserved">The names of the descriptors that System opens for each process of the service.</param>
    /// <param name="name">The name. It can be any text. The previous descriptor with this name is closed.</param>
    /// <param name="descriptor">The descriptor, which belongs to this object from now on, also when this method fails.</param>
    /// <exception cref="JsonRpcException">The name is not valid, or the service keeps too many.</exception>
    internal void Keep(string service, string[] reserved, string name, OwnedFd descriptor)
    {
        try
        {
            if (!ServiceName.IsWord(name)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The name of a descriptor is one word: it starts with a letter from a to z, and has only these letters, digits and hyphens.");
            if (reserved.Contains(name)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"System opens '{name}' for each process. The service cannot replace it.");
            if (!_services.TryGetValue(service, out SortedList<string, OwnedFd>? kept)) _services.Add(service, kept = new SortedList<string, OwnedFd>(StringComparer.Ordinal));
            if (!kept.ContainsKey(name) && kept.Count + reserved.Length >= MaxOfService) throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"A process can get at most {MaxOfService} descriptors.");
            if (kept.Remove(name, out OwnedFd? previous)) previous.Dispose();
            kept.Add(name, descriptor);
        }
        catch
        {
            descriptor.Dispose();
            throw;
        }
    }

    /// <summary>Gets what a service keeps. The descriptors still belong to this object.</summary>
    internal NamedDescriptor[] Get(string service) => _services.TryGetValue(service, out SortedList<string, OwnedFd>? kept) ? [.. kept.Select(static item => new NamedDescriptor(item.Key, item.Value))] : [];

    /// <summary>Closes from now on what no process will get any more.</summary>
    /// <param name="manager">The services.</param>
    /// <param name="deployments">What replaces them, or <see langword="null"/>. It has to follow the manager already.</param>
    internal void Follow(ServiceManager manager, DeploymentManager? deployments)
    {
        manager.Changed += Update;
        if (deployments is not null) deployments.Ended += Update;

        void Update() => CloseUnused(manager.List(), service => deployments?.IsReplacing(service) == true);
    }

    /// <summary>Closes what the services keep that are gone, or that do not run and will not start by themselves.</summary>
    /// <param name="services">The state of all services.</param>
    /// <param name="isReplaced">Tells whether another version of a service comes, or the one from before.</param>
    internal void CloseUnused(ServiceStatus[] services, Func<string, bool> isReplaced)
    {
        foreach ((string id, SortedList<string, OwnedFd> kept) in _services)
        {
            if (Array.Exists(services, service => service.Id == id && service.State is not (ServiceState.Stopped or ServiceState.Failed)) || isReplaced(id)) continue;
            _services.Remove(id);
            Close(kept);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (SortedList<string, OwnedFd> kept in _services.Values) Close(kept);
        _services.Clear();
    }

    private static void Close(SortedList<string, OwnedFd> kept)
    {
        foreach (OwnedFd descriptor in kept.Values) descriptor.Dispose();
    }
}
