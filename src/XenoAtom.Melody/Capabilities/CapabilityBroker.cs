// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Capabilities;

/// <summary>
/// Binding record maintained by <see cref="CapabilityBroker"/> for an active supervised component instance.
/// </summary>
public sealed class ComponentInstanceBinding
{
    internal ComponentInstanceBinding(CapabilityLease lease, CapabilityGrant grant)
    {
        Lease = lease;
        Grant = grant;
    }

    /// <summary>Gets the mediating capability lease.</summary>
    public CapabilityLease Lease { get; }

    /// <summary>Gets the immutable capability grant approved by policy.</summary>
    public CapabilityGrant Grant { get; }
}

/// <summary>
/// Supervisor-owned capability broker that resolves <see cref="ComponentManifest"/> requests against an
/// immutable <see cref="PolicyCatalog"/>, binds endpoints and leases to concrete launches, mediates
/// attenuation, and enforces generation/lease revocation without trusting client-supplied IDs or FD numbers.
/// </summary>
public sealed class CapabilityBroker
{
    private readonly object _lock = new();
    private readonly Dictionary<ulong, ComponentInstanceBinding> _bindings = new();
    private PolicyCatalog _activeCatalog;
    private ulong _nextLeaseId;

    /// <summary>
    /// Initializes a new <see cref="CapabilityBroker"/> with the initial supervisor-owned <see cref="PolicyCatalog"/>.
    /// </summary>
    /// <param name="catalog">The active policy catalog.</param>
    public CapabilityBroker(PolicyCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        _activeCatalog = catalog;
    }

    /// <summary>Gets the currently active immutable <see cref="PolicyCatalog"/>.</summary>
    public PolicyCatalog ActiveCatalog
    {
        get
        {
            lock (_lock)
            {
                return _activeCatalog;
            }
        }
    }

    /// <summary>
    /// Replaces the active policy catalog with a new generation's catalog and optionally revokes
    /// all leases issued by the previous catalog, including same-generation policy replacements.
    /// </summary>
    /// <param name="newCatalog">The replacement policy catalog.</param>
    /// <param name="revokePreviousGenerations">Whether to revoke leases issued before the catalog replacement.</param>
    /// <returns>The number of leases revoked.</returns>
    public int UpdateCatalog(PolicyCatalog newCatalog, bool revokePreviousGenerations = true)
    {
        ArgumentNullException.ThrowIfNull(newCatalog);
        int revoked = 0;
        lock (_lock)
        {
            bool changed = !ReferenceEquals(_activeCatalog, newCatalog);
            _activeCatalog = newCatalog;
            if (revokePreviousGenerations && changed)
            {
                foreach (ComponentInstanceBinding binding in _bindings.Values)
                {
                    if (binding.Lease.Revoke())
                    {
                        revoked++;
                    }
                }
                _bindings.Clear();
            }
        }

        return revoked;
    }

    /// <summary>
    /// Evaluates <paramref name="manifest"/> against the active policy catalog and, if permitted,
    /// registers a new <see cref="ComponentInstanceBinding"/> tied to the concrete launch identity.
    /// </summary>
    /// <param name="manifest">The component's capability request manifest.</param>
    /// <param name="processId">The strictly positive OS PID of the launched component.</param>
    /// <param name="uid">The assigned UID of the launched component.</param>
    /// <param name="gid">The assigned GID of the launched component.</param>
    /// <param name="binding">Receives the created instance binding when permitted.</param>
    /// <returns>The <see cref="PolicyEvaluationResult"/> describing approval or denial reasons.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The process ID is not strictly positive.</exception>
    public PolicyEvaluationResult RegisterComponent(
        ComponentManifest manifest,
        int processId,
        uint uid,
        uint gid,
        out ComponentInstanceBinding? binding)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(processId);
        binding = null;

        lock (_lock)
        {
            PolicyEvaluationResult evaluation = CapabilityPolicyEvaluator.Evaluate(_activeCatalog, manifest);
            if (!evaluation.IsAllowed || evaluation.Grant is null)
            {
                return evaluation;
            }

            ulong leaseId = checked(++_nextLeaseId);
            var lease = new CapabilityLease(leaseId, evaluation.Grant.ComponentId, evaluation.Grant.GenerationId, processId, uid, gid);
            binding = new ComponentInstanceBinding(lease, evaluation.Grant);
            _bindings.Add(leaseId, binding);
            return evaluation;
        }
    }

    /// <summary>
    /// Authorizes a <see cref="DirectoryCapability"/> for the broker-tracked lease <paramref name="leaseId"/>,
    /// intersecting <paramref name="requestedRights"/> with the lease's policy grant.
    /// </summary>
    /// <param name="leaseId">Broker-issued lease identifier.</param>
    /// <param name="directoryName">Logical directory name.</param>
    /// <param name="requestedRights">Requested subset of directory rights.</param>
    /// <param name="capability">Receives the authorized <see cref="DirectoryCapability"/> on success.</param>
    /// <returns><see langword="true"/> if authorized and active; otherwise <see langword="false"/>.</returns>
    public bool TryAuthorizeDirectory(
        ulong leaseId,
        string directoryName,
        DirectoryRights requestedRights,
        out DirectoryCapability? capability)
    {
        capability = null;
        if (string.IsNullOrWhiteSpace(directoryName) || requestedRights == DirectoryRights.None ||
            (requestedRights & ~DirectoryRights.All) != 0)
        {
            return false;
        }

        lock (_lock)
        {
            if (!_bindings.TryGetValue(leaseId, out ComponentInstanceBinding? binding) ||
                binding.Lease.IsRevoked ||
                !binding.Grant.Directories.TryGetValue(directoryName, out ResolvedDirectoryGrant? granted))
            {
                return false;
            }

            DirectoryRights effective = granted.Rights & requestedRights;
            if (requestedRights != DirectoryRights.None && effective == DirectoryRights.None)
            {
                return false;
            }

            capability = new DirectoryCapability(
                granted.Name,
                granted.HostPath,
                effective,
                binding.Lease,
                granted.NoSymlinks,
                granted.NoCrossMount);
            return true;
        }
    }

    /// <summary>
    /// Authorizes a <see cref="DeviceCapability"/> for the broker-tracked lease <paramref name="leaseId"/>.
    /// </summary>
    /// <param name="leaseId">Broker-issued lease identifier.</param>
    /// <param name="deviceName">Logical device name.</param>
    /// <param name="requestReadWrite">Whether read-write access is requested.</param>
    /// <param name="capability">Receives the authorized <see cref="DeviceCapability"/> on success.</param>
    /// <returns><see langword="true"/> if authorized and active; otherwise <see langword="false"/>.</returns>
    public bool TryAuthorizeDevice(
        ulong leaseId,
        string deviceName,
        bool requestReadWrite,
        out DeviceCapability? capability)
    {
        capability = null;
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_bindings.TryGetValue(leaseId, out ComponentInstanceBinding? binding) ||
                binding.Lease.IsRevoked ||
                !binding.Grant.Devices.TryGetValue(deviceName, out ResolvedDeviceGrant? granted))
            {
                return false;
            }

            if (requestReadWrite && !granted.ReadWrite)
            {
                return false;
            }

            capability = new DeviceCapability(
                granted.Name,
                granted.DevicePath,
                requestReadWrite && granted.ReadWrite,
                granted.AllowIoctl,
                binding.Lease);
            return true;
        }
    }

    /// <summary>
    /// Authorizes a bound <see cref="ServiceEndpoint"/> for the broker-tracked lease <paramref name="leaseId"/>.
    /// </summary>
    /// <param name="leaseId">Broker-issued lease identifier.</param>
    /// <param name="serviceName">Logical service name.</param>
    /// <param name="endpoint">Receives the bound <see cref="ServiceEndpoint"/> on success.</param>
    /// <returns><see langword="true"/> if authorized and active; otherwise <see langword="false"/>.</returns>
    public bool TryAuthorizeService(
        ulong leaseId,
        string serviceName,
        out ServiceEndpoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrWhiteSpace(serviceName))
        {
            return false;
        }

        lock (_lock)
        {
            if (!_bindings.TryGetValue(leaseId, out ComponentInstanceBinding? binding) ||
                binding.Lease.IsRevoked ||
                !binding.Grant.Services.Contains(serviceName))
            {
                return false;
            }

            endpoint = new ServiceEndpoint(serviceName, binding.Lease);
            return true;
        }
    }

    /// <summary>
    /// Validates kernel-supplied peer credentials against a broker-tracked lease.
    /// </summary>
    /// <param name="leaseId">Broker-issued lease identifier.</param>
    /// <param name="peerCredentials">Kernel-supplied peer credentials (<c>ucred</c>).</param>
    /// <param name="requireExactPid">Whether to require exact PID match.</param>
    /// <returns><see langword="true"/> if the lease is active and matches <paramref name="peerCredentials"/>.</returns>
    public bool ValidatePeerCredentials(ulong leaseId, UCred peerCredentials, bool requireExactPid = true)
    {
        lock (_lock)
        {
            if (!_bindings.TryGetValue(leaseId, out ComponentInstanceBinding? binding) || binding.Lease.IsRevoked)
            {
                return false;
            }

            if (peerCredentials.Uid != binding.Lease.Uid || peerCredentials.Gid != binding.Lease.Gid)
            {
                return false;
            }

            if (peerCredentials.Pid <= 0 ||
                (requireExactPid && (binding.Lease.ProcessId <= 0 || peerCredentials.Pid != binding.Lease.ProcessId)))
            {
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Revokes a single component lease by its broker-issued <paramref name="leaseId"/>.
    /// </summary>
    /// <param name="leaseId">The lease ID to revoke.</param>
    /// <returns><see langword="true"/> if the lease existed and was transitioned to revoked.</returns>
    public bool RevokeLease(ulong leaseId)
    {
        lock (_lock)
        {
            return _bindings.TryGetValue(leaseId, out ComponentInstanceBinding? binding) && binding.Lease.Revoke();
        }
    }

    /// <summary>
    /// Revokes all leases bound to <paramref name="generationId"/>.
    /// </summary>
    /// <param name="generationId">The generation ID to revoke.</param>
    /// <returns>The number of leases newly revoked.</returns>
    public int RevokeGeneration(string generationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        int count = 0;
        lock (_lock)
        {
            foreach (ComponentInstanceBinding binding in _bindings.Values)
            {
                if (string.Equals(binding.Lease.GenerationId, generationId, StringComparison.Ordinal) &&
                    binding.Lease.Revoke())
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Returns a snapshot of all currently active (non-revoked) leases.
    /// </summary>
    public IReadOnlyList<CapabilityLease> GetActiveLeases()
    {
        lock (_lock)
        {
            var active = new List<CapabilityLease>();
            foreach (ComponentInstanceBinding binding in _bindings.Values)
            {
                if (!binding.Lease.IsRevoked)
                {
                    active.Add(binding.Lease);
                }
            }

            return active;
        }
    }
}
