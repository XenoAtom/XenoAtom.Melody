// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// The replacement of all that this machine sets: by an earlier version, or by a file that somebody has. It is a new change, which the service tries as each other one.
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

    /// <summary>Replaces all that this machine sets by an earlier version. The other sources are those of today, and so is the schema. Edits keep what this version of Melody does not know, and this would replace it.</summary>
    private async Task<Candidate> CreateUndoAsync(Loaded loaded, Group group, StoredRevision version, ServiceCheck check)
    {
        if (SettingsLayers.FindUnknownDifference(group.Schema.Root, group.Overrides, version.Values) is { } unknown)
            return CreateRefusal(group, [new SettingProblem(string.Empty, $"The version {version.Revision} has something else for '{unknown}', which this version of Melody does not know. The other copy of the system can bring it back.")]);

        // System keeps no earlier passwords. The one of today can take the place of an earlier one, as long as it belongs to the same values.
        var problems = new List<SettingProblem>();
        JsonObject values = version.Values.DeepClone().AsObject();
        bool isOther = SettingsLayers.RestoreSecrets(group.Schema, values, group.Overrides, $"The version {version.Revision} had a password here that System does not have any more. Set the other values again instead, and type the password.", problems);
        if (problems.Count > 0) return CreateRefusal(group, problems);
        Candidate candidate = await CreateReplacementAsync(loaded, group, values, check);
        return candidate with { Notice = isOther ? "System does not keep earlier passwords, so the present ones stay." : null };
    }

    /// <summary>Replaces all that this machine sets by values that it has already saved, or that somebody brings.</summary>
    private async Task<Candidate> CreateReplacementAsync(Loaded loaded, Group group, JsonObject overrides, ServiceCheck check)
    {
        var problems = new List<SettingProblem>();
        SettingsLayers.CheckChanges(group.Schema, group.Overrides, overrides, problems);
        return problems.Count == 0 ? await CreateCandidateAsync(loaded, group, overrides, check) : CreateRefusal(group, problems);
    }

    private static Candidate CreateRefusal(Group group, List<SettingProblem> problems) => new(group.Overrides, group.Merged, Bound(problems));

    /// <summary>Replaces all that this machine sets for a group, see <see cref="ISettings.ApplyAsync"/>.</summary>
    internal Task<SettingProblem[]> ApplyAsync(ApplyRequest request, SettingsCaller caller, CancellationToken cancellationToken) =>
        BeginAsync(request.Id, caller, GetHash(request, SettingsJson.Default.ApplyRequest), request.Reason,
            operation => AcceptAsync(operation, request.Group, request.View, CreateAuthor(caller, request.Reason), CreateFrom(request.Overrides)), cancellationToken);

    /// <summary>Tells what a replacement would do now, see <see cref="ISettings.PreviewAsync"/>.</summary>
    internal async Task<SettingsPreview> PreviewAsync(string group, string overrides, SettingsCaller caller, CancellationToken cancellationToken)
    {
        if (Mode == SettingsMode.InMemory) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        Loaded loaded = await LoadAsync(group);
        Group found = loaded.Find(group);
        if (_trial?.Group == found) throw new JsonRpcException(SettingsErrorCodes.Busy, $"A change of {group} is on trial. Wait for it to end before previewing another change.");
        if (found.Uncertainty is { } uncertainty) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, uncertainty);
        string view = found.View;
        Candidate candidate = await CheckChangeAsync(loaded, found, CreateAuthor(caller, null), CreateFrom(overrides), waits: false, ThrowIfOld).WaitAsync(cancellationToken);
        ThrowIfOld();
        var preview = new SettingsPreview(candidate.Problems, candidate.Problems.Length > 0 ? [] : DescribeDifferences(found, candidate));
        if (GetMessageSize(preview, SettingsJson.Default.SettingsPreview) is var size and > MaxStateBytes)
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The description of what would change has {size} bytes, and an answer can only have {MaxStateBytes}.");
        return preview;

        void ThrowIfOld()
        {
            if (found.View != view || !IsCurrent(loaded)) throw CreateOldRevision(group);
        }
    }

    /// <summary>Reads the values that somebody brings, when they are checked.</summary>
    private Func<Loaded, Group, ServiceCheck, Task<Candidate>> CreateFrom(string overrides) => async (loaded, group, check) =>
    {
        if (Mode == SettingsMode.Rescue) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, DescribeMode());
        if (ReadObject(overrides) is not { } values) return CreateRefusal(group, [new SettingProblem(string.Empty, "This is not a JSON object with each name only once.")]);
        if (SettingsLayers.HasSecretNumber(overrides)) return CreateRefusal(group, [new SettingProblem(string.Empty, SettingsLayers.NoNumbers)]);
        var problems = new List<SettingProblem>();
        SettingsLayers.RestoreSecrets(group.Schema, values, group.Overrides, NoPassword, problems);
        if (problems.Count > 0) return CreateRefusal(group, problems);
        if (SettingsLayers.FindUnknownDifference(group.Schema.Root, group.Overrides, values) is { } unknown)
            return CreateRefusal(group, [new SettingProblem(string.Empty, $"This version of Melody does not know '{unknown}'. It can neither set it nor replace what this machine has for it.")]);

        // The same in another order is no change, so it needs no new version.
        return await CreateReplacementAsync(loaded, group, SettingsLayers.FindChanged(group.Schema, group.Overrides, values).Count == 0 ? group.Overrides : values, check);
    };

    private static JsonObject? ReadObject(string? json)
    {
        try
        {
            var values = JsonNode.Parse(json ?? string.Empty, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;

            // JsonObject leaves escaped characters unread until the values are written.
            _ = values?.ToJsonString();
            return values;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<StoredRevision[]> LoadHistoryAsync(Loaded loaded, Group group)
    {
        // Without an owner there is none, and the setup mode does not look at the disk.
        if (Mode == SettingsMode.InMemory || loaded.Owner.Signer is not { } signer) return [];
        await _files.WaitAsync();
        try
        {
            return await Task.Run(() => _store.LoadHistory(loaded.Holder.Id, group.Schema.Name, signer));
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
