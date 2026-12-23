// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Finds out which services have to end before another one, when the machine is switched off.</summary>
internal static class ServiceStopOrder
{
    /// <summary>The service that ends after all others, because it stores their last messages.</summary>
    internal const string LogService = "melody.log";

    /// <summary>
    /// Gets the users of each service. A user has an open connection to it, or the plan says that it uses one of its contracts or waits for one of its conditions. When services use each other
    /// in a circle, the one goes first that has fewer users in the open connections, because they show what is really used now.
    /// </summary>
    /// <param name="plan">The plan.</param>
    /// <param name="running">The ids of the services that run. All of them are in the plan.</param>
    /// <param name="connections">The open connections: the client and the provider. Others than <paramref name="running"/> are ignored.</param>
    /// <returns>For each service that runs, those that have to end before. There is no circle in it.</returns>
    internal static Dictionary<string, string[]> Create(BootPlan plan, IReadOnlyCollection<string> running, IEnumerable<(string Client, string Provider)> connections)
    {
        Dictionary<string, HashSet<string>> connected = CreateGraph(), all = CreateGraph();
        foreach ((string client, string provider) in connections)
        {
            Add(connected, client, provider);
            Add(all, client, provider);
        }
        foreach (string id in running)
        {
            ServiceManifest manifest = plan.Find(id)!.Manifest;
            foreach (ContractRequest request in manifest.Use.Contracts)
            {
                if (plan.FindProvider(request.Contract, request.Version.Major, out _) is { } provider) Add(all, id, provider);
            }
            foreach (string condition in manifest.WaitFor)
            {
                if (Array.Find(plan.Services, service => service.Manifest.Sets.Contains(condition)) is { } setter) Add(all, id, setter.Id);
            }
        }

        // One after the other, always the one with the fewest direct and indirect users among the rest. Without a circle, it has none. With one, it is in a circle that nobody outside uses.
        var before = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var rest = new HashSet<string>(all.Keys, StringComparer.Ordinal);
        while (rest.Count > 0)
        {
            string next = rest.OrderBy(id => CountUsers(all, id, rest)).ThenBy(id => CountUsers(connected, id, rest)).ThenBy(static id => id, StringComparer.Ordinal).First();
            rest.Remove(next);
            before.Add(next, [.. all[next].Where(before.ContainsKey).Order(StringComparer.Ordinal)]);
        }
        // The crash service receives what the others leave when they crash at their end.
        foreach (string last in (ReadOnlySpan<string>)[ServiceCrashes.CrashService, LogService])
        {
            if (running.Contains(last)) before[last] = [.. before.Keys.Order(StringComparer.Ordinal)];
        }
        return before;

        // What the last ones use themselves does not count, because they are the last ones in any case.
        Dictionary<string, HashSet<string>> CreateGraph() => running.Where(static id => id is not (LogService or ServiceCrashes.CrashService)).ToDictionary(static id => id, static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

        static void Add(Dictionary<string, HashSet<string>> graph, string user, string provider)
        {
            if (user != provider && graph.ContainsKey(user) && graph.TryGetValue(provider, out HashSet<string>? users)) users.Add(user);
        }
    }

    private static int CountUsers(Dictionary<string, HashSet<string>> graph, string id, HashSet<string> rest)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { id };
        var next = new Stack<string>([id]);
        while (next.TryPop(out string? current))
        {
            foreach (string user in graph[current])
            {
                if (rest.Contains(user) && found.Add(user)) next.Push(user);
            }
        }
        return found.Count;
    }
}
