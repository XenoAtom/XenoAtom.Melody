// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.ManagerHarness;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Does anything at any time with random services, and checks after each step that nobody waits for ever.</summary>
[TestClass]
public sealed class ServiceManagerRandomTests
{
    private static readonly string[] s_ids = ["app", "app.of-a-person", "a", "b", "c", "d", "e", "melody.log"];

    [TestMethod]
    public async Task NobodyWaitsForEver()
    {
        // Each seed has a loop of its own, so they can run at the same time.
        await Parallel.ForAsync(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 4 }, static async (seed, _) =>
        {
            try
            {
                await RunAsync(seed);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}: {exception.Message}", exception);
            }
        });
    }

    private static async Task RunAsync(int seed)
    {
        var random = new Random(seed);

        // A service only waits for conditions of the next ones, so there is no circle in the conditions.
        ServiceEntry[] services = [.. s_ids.Select((id, index) =>
        {
            string[] uses = [.. s_ids.Where(other => other != id && !IsApp(other) && random.Next(4) == 0)];
            string[] waitFor = [.. s_ids.Skip(index + 1).Where(other => !IsApp(other) && random.Next(3) == 0).Select(static other => $"{other}-ok")];
            return IsApp(id) ? App(id, uses, waitFor) : Service(id, uses, waitFor, sets: [$"{id}-ok"]);
        })];
        var plan = new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget { Services = [.. s_ids.Where(static id => id != "app.of-a-person")], Required = ["a"] } }, Services = services };
        await using var harness = new ManagerHarness(plan, new Random(seed));
        harness.Launcher.Prepare = process =>
        {
            if (random.Next(10) == 0) throw new IOException("no memory");
            process.OnStart = Choose(static () => Task.CompletedTask, static () => Task.CompletedTask, FakeProcess.Never, static () => FakeProcess.Fail("no disk"), static () => FakeProcess.Fail("gone", JsonRpcErrorCodes.Unavailable));
            process.OnPing = Choose(static () => Task.CompletedTask, static () => Task.CompletedTask, static () => Task.CompletedTask, FakeProcess.Never);
            if (random.Next(3) == 0) process.OnStop = static (_, _) => FakeProcess.Never();
            process.IsAbortIgnored = random.Next(3) == 0;
            process.IsKillIgnored = random.Next(10) == 0;

            Func<Task> Choose(params Func<Task>[] answers) => answers[random.Next(answers.Length)];
        };

        var starts = new List<Task>();
        var stops = new List<Task>();
        for (int step = 0; step < 60; step++)
        {
            // Some of them come without a pause, so that the manager has not finished with the one before.
            string id = s_ids[random.Next(s_ids.Length)];
            FakeProcess? process = harness.Launcher.Processes.LastOrDefault(process => process.Id == id);
            switch (random.Next(12))
            {
                case 0 or 1 or 2:
                    await harness.ConnectAsync(id);
                    break;
                case 3:
                    starts.Add(await harness.RunAsync(manager => manager.StartAsync(id, "developer")));
                    break;
                case 4:
                    stops.Add(await harness.RunAsync(manager => manager.StopAsync(id)));
                    break;
                case 5:
                    starts.Add(await harness.RunAsync(manager => manager.RestartAsync(id, "developer")));
                    break;
                case 6 when !IsApp(id):
                    await harness.RunAsync(manager => manager.SetCondition($"{id}-ok", random.Next(4) != 0, id));
                    break;
                case 7:
                    if (random.Next(2) == 0) process?.End(signal: 11);
                    else process?.End(exitCode: 0);
                    break;
                case 8:
                    process?.Disconnect(random.Next(2) == 0 ? null : "bad packet");
                    break;
                case 9:
                    // Two things in the same moment.
                    await harness.RunAsync(manager =>
                    {
                        process?.End(exitCode: 1);
                        stops.Add(manager.StopAsync(id));
                        harness.Connect(id);
                    });
                    break;
                default:
                    await harness.AdvanceAsync(random.NextDouble() * random.NextDouble() * 20);
                    break;
            }
            await harness.VerifyNobodyIsForgottenAsync();
        }

        // Each condition becomes true, and each process answers from now on. So every start ends, one way or the other.
        harness.Launcher.Prepare = null;
        for (int i = 0; i < 12; i++)
        {
            await harness.RunAsync(static manager => Array.ForEach(s_ids, id =>
            {
                if (!IsApp(id)) manager.SetCondition($"{id}-ok", true, id);
            }));
            await harness.AdvanceAsync(10);
        }
        foreach (string id in s_ids) Assert.AreEqual(0, harness.GetWaiting(id), id);
        await EndAsync(starts);
        await EndAsync(stops);

        (string, string)[] connections = [.. Enumerable.Range(0, 6).Select(_ => (s_ids[random.Next(s_ids.Length)], s_ids[random.Next(s_ids.Length)]))];
        starts = [await harness.RunAsync(static manager => manager.StartAsync("a", "developer"))];
        Task stopped = await harness.RunAsync(manager => manager.StopAllAsync(connections, keepsLog: false, CancellationToken.None));
        await harness.AdvanceAsync(10);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await EndAsync(starts);

        static bool IsApp(string id) => id.StartsWith("app", StringComparison.Ordinal);

        static async Task EndAsync(List<Task> calls)
        {
            foreach (Task call in calls)
            {
                try
                {
                    await call.WaitAsync(ManagerHarness.Timeout);
                }
                catch (JsonRpcException)
                {
                    // With a reason. Only a TimeoutException would mean that it waits for ever.
                }
            }
        }
    }
}
