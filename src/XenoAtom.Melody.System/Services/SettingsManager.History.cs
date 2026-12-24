// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// The earlier versions of what this machine sets. The return to one of them is a new change, which the service tries as each other one.
internal sealed partial class SettingsManager
{
    /// <inheritdoc />
    public async IAsyncEnumerable<SettingsRevision> GetHistoryAsync(string group, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Loaded loaded = await LoadAsync(group);
        Group found = loaded.Find(group);
        StoredRevision[] versions = await LoadHistoryAsync(loaded, found);
        for (int i = 0; i < versions.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StoredRevision version = versions[i];

            // The version 0 is the first one of all. What was there before the others that are the last ones here, nobody knows.
            JsonObject? before = i + 1 < versions.Length ? versions[i + 1].Values : version.Revision == 0 ? [] : null;
            yield return new SettingsRevision(version.Revision, version.Time, version.By, version.For, version.Reason, before is null ? [] : DescribeChanged(found.Schema, before, version.Values), version.AllowedBy);
        }
    }

    /// <summary>Brings an earlier version back, see <see cref="ISettings.UndoAsync"/>.</summary>
    internal Task<SettingProblem[]> UndoAsync(UndoRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, GetHash(request, SettingsJson.Default.UndoRequest), request.Reason,
            operation => AcceptAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request)), cancellationToken);

    /// <summary>Reads the version of a request when it is checked. From then on, only its values count, and not its number.</summary>
    private Func<Loaded, Group, ServiceCheck, Task<Candidate>> CreateFrom(UndoRequest request) => async (loaded, group, check) =>
    {
        if (Mode == SettingsMode.Rescue) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        return await CreateUndoAsync(loaded, group, await FindVersionAsync(loaded, group, request.Earlier), check);
    };

    /// <summary>Finds a version of what this machine has set for a group.</summary>
    /// <exception cref="JsonRpcException">There is no such version (<see cref="JsonRpcErrorCodes.NotFound"/>), or the disk cannot be read (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    private async Task<StoredRevision> FindVersionAsync(Loaded loaded, Group group, int revision) =>
        Array.Find(await LoadHistoryAsync(loaded, group), version => version.Revision == revision)
        ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no version {revision} of the settings of {group.Schema.Name} that can be used. The history lists those that are there.");

    /// <summary>Replaces all that this machine sets by an earlier version. The other sources are those of today, and so is the schema.</summary>
    private async Task<Candidate> CreateUndoAsync(Loaded loaded, Group group, StoredRevision version, ServiceCheck check)
    {
        // Edits keep what this version of Melody does not know. Here, everything would be replaced.
        if (SettingsLayers.FindUnknownDifference(group.Schema.Root, group.Overrides, version.Values) is { } unknown)
            return new Candidate(group.Overrides, group.Merged, [new SettingProblem(string.Empty, $"The version {version.Revision} has something else for '{unknown}', which this version of Melody does not know. The other copy of the system can bring it back.")]);
        var problems = new List<SettingProblem>();
        SettingsLayers.CheckChanges(group.Schema, group.Overrides, version.Values, problems);
        return problems.Count == 0 ? await CreateCandidateAsync(loaded, group, version.Values, check) : new Candidate(group.Overrides, group.Merged, Bound(problems));
    }

    private async Task<StoredRevision[]> LoadHistoryAsync(Loaded loaded, Group group)
    {
        // Without an owner there is none, and the setup mode does not look at the disk.
        if (Mode == SettingsMode.InMemory || loaded.Owner.Signer is not { } signer) return [];
        await _files.WaitAsync();
        try
        {
            return await Task.Run(() => _store.LoadHistory(loaded.Service.Id, group.Schema.Name, signer));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The earlier settings of {group.Schema.Name} cannot be read: {exception.Message}");
        }
        finally
        {
            _files.Release();
        }
    }

    private static string[] DescribeChanged(SettingsSchema schema, JsonObject before, JsonObject after)
    {
        List<string[]> changed = SettingsLayers.FindChanged(schema, before, after);
        return changed.Count <= MaxEdits ? [.. changed.Select(SettingPath.Join)] : [.. changed.Select(static path => SettingPath.Join([path[0]])).Distinct()];
    }
}
