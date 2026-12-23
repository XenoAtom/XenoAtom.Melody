// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>What the service needs of System.</summary>
internal sealed class FakeServices : IServices
{
    private int _powerOffs, _restarts;

    /// <summary>Gets how often the machine was asked to switch off.</summary>
    internal int PowerOffs => Volatile.Read(ref _powerOffs);

    /// <summary>Gets how often the machine was asked to restart.</summary>
    internal int Restarts => Volatile.Read(ref _restarts);

    /// <summary>Gets or sets what the call does.</summary>
    internal Func<Task> OnPowerOff { get; set; } = static () => Task.CompletedTask;

    public Task PowerOffAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _powerOffs);
        return OnPowerOff();
    }

    public Task RebootAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _restarts);
        return Task.CompletedTask;
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StopAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RestartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken) => throw new NotSupportedException();
}
