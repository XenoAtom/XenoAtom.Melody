// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The order in which services stop.</summary>
[TestClass]
public sealed class ServiceStopOrderTests
{
    [TestMethod]
    public void Plan_CountsWhenThereIsNoConnection() =>
        Verify([Service("a", uses: ["b"]), Service("b", waitFor: ["ok"]), Service("c", sets: ["ok"]), Service("d")], [], "a:", "b: a", "c: b", "d:");

    [TestMethod]
    public void Connections_AreStrongerThanThePlan() =>
        Verify([Service("a", uses: ["b"]), Service("b", uses: ["a"])], [("b", "a")], "a: b", "b:");

    [TestMethod]
    public void Circle_IsOpenedWhereNobodyOutsideUsesIt() =>
        // a and b use each other, both use c, and d uses a.
        Verify([Service("a", uses: ["b", "c"]), Service("b", uses: ["a", "c"]), Service("c"), Service("d", uses: ["a"])], [], "a: d", "b: a", "c: a b", "d:");

    [TestMethod]
    public void LogService_IsTheLast_AlsoWhenItUsesSomething() =>
        Verify([Service("a"), Service("b", uses: ["melody.log"]), Service("melody.log", uses: ["a"])], [("melody.log", "b")], "a:", "b:", "melody.log: a b");

    [TestMethod]
    public void CrashService_StopsAfterAllThatCanCrash() =>
        Verify([Service("a"), Service("melody.crash", uses: ["a", "melody.log"]), Service("melody.log")], [("melody.crash", "a")], "a:", "melody.crash: a", "melody.log: a melody.crash");

    [TestMethod]
    public void WhatDoesNotRun_IsIgnored()
    {
        BootPlan plan = CreatePlan([Service("a", uses: ["b"]), Service("b")]);
        Dictionary<string, string[]> order = ServiceStopOrder.Create(plan, ["b"], [("a", "b"), ("client", "b"), ("b", "b"), ("b", "melody.system")]);
        Assert.HasCount(1, order);
        Assert.IsEmpty(order["b"]);
    }

    private static void Verify(ServiceEntry[] services, (string, string)[] connections, params string[] expected)
    {
        Dictionary<string, string[]> order = ServiceStopOrder.Create(CreatePlan(services), [.. services.Select(static service => service.Id)], connections);
        CollectionAssert.AreEqual(expected, order.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => $"{pair.Key}: {string.Join(' ', pair.Value)}".TrimEnd()).ToArray());
    }

    private static BootPlan CreatePlan(ServiceEntry[] services) => new() { DefaultTarget = "test", Targets = new() { ["test"] = new() }, Services = services };
}
