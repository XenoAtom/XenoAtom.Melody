// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Clock.Contracts;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.GrantedProbeService;

[MelodyService("test.granted")]
[UseStateDirectory]
[UseNetwork(Listen = [53, 8080])]
[UseDevice("input")]
[UseKernelRight(KernelRight.SetTime)]
[ServiceLimits(MemoryMiB = 128)]
#pragma warning disable CS9113 // The probe calls the clock without its interface. The SDK looks for the contracts of a service in its constructor.
internal sealed class GrantedProbeService(ServiceContext context, IServices services, IDisplay display, IClock clock) : IGrantedProbe
#pragma warning restore CS9113
{
    public Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken) => Task.FromResult(ProbeActions.GetProcess());

    public Task<string> TryAsync(string action, string argument, CancellationToken cancellationToken) =>
        ProbeActions.TryAsync(context, action, argument.Replace("{state}", context.StateDirectory, StringComparison.Ordinal), cancellationToken);

    public async Task<string[]> ListServicesAsync(CancellationToken cancellationToken) => [.. (await services.ListAsync(cancellationToken)).Select(static service => service.Id)];

    public async Task<ProbePicture?> CaptureAsync(int? surface, CancellationToken cancellationToken)
    {
        try
        {
            CapturedImage image = await display.CaptureAsync(surface, cancellationToken);
            using OwnedFd file = image.Pixels;
            return ProbeActions.Describe(image);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            return null;
        }
    }
}
