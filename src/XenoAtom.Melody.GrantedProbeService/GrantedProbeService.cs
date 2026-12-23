// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.GrantedProbeService;

[MelodyService("test.granted")]
[UseStateDirectory]
[UseNetwork(Listen = [8080])]
[UseDevice("input")]
[UseKernelRight(KernelRight.SetTime)]
[ServiceLimits(MemoryMiB = 128)]
internal sealed class GrantedProbeService(ServiceContext context, IServices services) : IGrantedProbe
{
    public Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken) => Task.FromResult(ProbeActions.GetProcess());

    public Task<string> TryAsync(string action, string argument, CancellationToken cancellationToken) =>
        ProbeActions.TryAsync(context.Loop, action, argument.Replace("{state}", context.StateDirectory, StringComparison.Ordinal), cancellationToken);

    public async Task<string[]> ListServicesAsync(CancellationToken cancellationToken) => [.. (await services.ListAsync(cancellationToken)).Select(static service => service.Id)];
}
