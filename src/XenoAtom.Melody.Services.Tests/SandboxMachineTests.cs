// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class SandboxMachineTests
{
    [TestMethod]
    public async Task Service_RunsAsInTheImage()
    {
        using var machine = new SandboxMachine();
        var manifest = new ServiceManifest { Id = "test.counter", Version = "1.0.0", Entry = "XenoAtom.Melody.Services.Tests.dll", Start = ServiceStart.Demand, Use = new() { State = true } };
        await using SandboxedService service = machine.Spawn(manifest, new ServiceRule { Id = "test.counter", Uid = 910, Limits = new() { MemoryMiB = 128 } });
        service.Provide<IStore>("test.store", new FakeStore { Value = 5 });
        await service.StartAsync();

        ICounter counter = await service.OpenAsync<ICounter>("test.counter", []);
        Assert.AreEqual(7, await counter.AddAsync(2));
        Assert.AreEqual($"{machine.StateRoot}/test.counter", await counter.DoAsync("directory"));

        await service.Process.StopAsync(default);
        Assert.AreEqual(0, (await service.WaitForExitAsync()).ExitCode);
    }
}
