// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class ChangeGateTests
{
    [TestMethod]
    public async Task SecondChange_IsRefused_UntilTheFirstHasEnded()
    {
        await using var harness = new ManagerHarness(ManagerHarness.Service("a"));
        var gate = new ChangeGate(harness.Manager.Loop);
        await harness.RunAsync(_ =>
        {
            Assert.IsNull(gate.Busy);
            gate.ThrowIfBusy(7);
            ChangeGate.Pass first = gate.Enter("The first one runs.", 7);
            Assert.AreEqual("The first one runs.", gate.Busy);
            JsonRpcException refused = Assert.ThrowsExactly<JsonRpcException>(() => gate.Enter("The second one runs.", 8));
            Assert.AreEqual((8, "The first one runs."), (refused.Code, refused.Message));
            Assert.AreEqual(9, Assert.ThrowsExactly<JsonRpcException>(() => gate.ThrowIfBusy(9)).Code);

            first.Dispose();
            Assert.IsNull(gate.Busy);
            using ChangeGate.Pass second = gate.Enter("The second one runs.", 7);
            first.Dispose();
            Assert.AreEqual("The second one runs.", gate.Busy, "The end of an earlier change does not end this one.");
        });
    }

    [TestMethod]
    public async Task Opened_ComesAfterTheOwnerHasToldItsResult()
    {
        await using var harness = new ManagerHarness(ManagerHarness.Service("a"));
        var gate = new ChangeGate(harness.Manager.Loop);
        var events = new List<string>();
        await harness.RunAsync(_ =>
        {
            gate.Opened += () => events.Add($"opened, busy: {gate.Busy ?? "nothing"}");
            ChangeGate.Pass pass = gate.Enter("The first one runs.", 1);
            pass.Dispose();
            events.Add("result");
        });
        Assert.AreSequenceEqual(["result", "opened, busy: nothing"], events);

        events.Clear();
        await harness.RunAsync(_ =>
        {
            gate.Enter("The first one runs.", 1).Dispose();
            gate.Enter("The second one runs.", 1);
        });
        Assert.AreSequenceEqual(["opened, busy: The second one runs."], events);
    }

    [TestMethod]
    public async Task AnotherThread_CannotUseIt()
    {
        await using var harness = new ManagerHarness(ManagerHarness.Service("a"));
        var gate = new ChangeGate(harness.Manager.Loop);
        Assert.ThrowsExactly<InvalidOperationException>(() => gate.Enter("This one runs.", 1));
        ChangeGate.Pass pass = await harness.RunAsync(_ => gate.Enter("This one runs.", 1));
        Assert.ThrowsExactly<InvalidOperationException>(pass.Dispose);
        await harness.RunAsync(_ => pass.Dispose());
    }
}
