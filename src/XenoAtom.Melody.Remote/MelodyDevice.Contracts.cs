// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>How a method of a contract is called.</summary>
public enum ContractMethodKind
{
    /// <summary>It has one answer.</summary>
    Call,

    /// <summary>It gives several values, one after the other.</summary>
    Stream,

    /// <summary>It has no answer.</summary>
    OneWay,
}

/// <summary>A contract, as its service describes it.</summary>
/// <param name="Name">The name, such as <c>melody.time</c>.</param>
/// <param name="Version">The version, such as <c>1.2</c>.</param>
/// <param name="Description">What it is for.</param>
/// <param name="Methods">Its methods.</param>
/// <param name="Schemas">The JSON Schema of each type, by its name. A schema refers to another one with <c>#/components/schemas/&lt;name&gt;</c>.</param>
public sealed record ContractDescription(string Name, string Version, string? Description, ContractMethod[] Methods, JsonElement? Schemas);

/// <summary>A method of a contract.</summary>
/// <param name="Name">The full name, such as <c>melody.time/setTime</c>.</param>
/// <param name="Kind">How it is called.</param>
/// <param name="Description">What it does.</param>
/// <param name="Permission">The permission that it needs, or <see langword="null"/>. The paired PC has all of them.</param>
/// <param name="IsIdempotent">Whether it can be called twice without harm.</param>
/// <param name="DeadlineSeconds">How long it can take, or <see langword="null"/> for the default.</param>
/// <param name="Parameters">Its parameters.</param>
/// <param name="Result">The JSON Schema of its answer or of each value, or <see langword="null"/> when it has none.</param>
public sealed record ContractMethod(string Name, ContractMethodKind Kind, string? Description, string? Permission, bool IsIdempotent, double? DeadlineSeconds, ContractParameter[] Parameters, JsonElement? Result);

/// <summary>A parameter of a method.</summary>
/// <param name="Name">The name.</param>
/// <param name="IsRequired">Whether a call needs it.</param>
/// <param name="Description">What it means.</param>
/// <param name="Schema">Its JSON Schema.</param>
public sealed record ContractParameter(string Name, bool IsRequired, string? Description, JsonElement Schema);

/// <summary>The answer of a method that was called by its name.</summary>
/// <param name="Values">The answer, the values of a stream, or nothing for a method without an answer.</param>
/// <param name="HasMore">Whether the stream had not ended.</param>
/// <param name="Messages">What the service has written to the log meanwhile, when the method can change something.</param>
public sealed record ContractAnswer(JsonElement[] Values, bool HasMore, LogEntry[] Messages);

public sealed partial class MelodyDevice
{
    private static readonly JsonRpcDynamicMethod s_discover = new("rpc.discover") { IsIdempotent = true };

    /// <summary>Gets the description of a contract from the service that offers it.</summary>
    /// <param name="contract">The name of the contract, such as <c>melody.time</c>.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The description.</returns>
    /// <exception cref="JsonRpcException">The machine has no such contract, or it does not answer.</exception>
    public async Task<ContractDescription> DescribeAsync(string contract, int version = 1, CancellationToken cancellationToken = default)
    {
        JsonElement document = await OpenDynamic(contract, version).CallAsync(s_discover, null, cancellationToken).ConfigureAwait(false);
        JsonElement info = document.GetProperty("info");
        JsonElement? schemas = document.TryGetProperty("components", out JsonElement components) && components.TryGetProperty("schemas", out JsonElement all) ? all : null;
        return new ContractDescription(info.GetProperty("title").GetString()!, info.GetProperty("version").GetString()!, GetText(info, "description"),
            [.. document.GetProperty("methods").EnumerateArray().Select(ReadMethod)], schemas);
    }

    /// <summary>
    /// Calls a method of any contract, also of one that this program does not know. The methods with which a disk is erased or gets a system are refused, because whoever calls a method by its name is an
    /// agent or a script. Settings can only be read: <see cref="ChangeSettingsAsync"/> follows a change to its end, and a single call does not.
    /// </summary>
    /// <param name="method">The full name, such as <c>melody.time/setTime</c>. It has the major version when this is not 1: <c>sample.clock.v2/setTime</c>.</param>
    /// <param name="parameters">An object with the parameters by their name, an array, or <see langword="null"/>.</param>
    /// <param name="maxValues">How many values of a stream are read at most.</param>
    /// <param name="maxTime">How long a stream is read at most.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="MelodyDeviceException">The contract has no such method, the name is wrong, or only a person can order this with <c>melody setup</c>, or it changes settings. Nothing was sent then.</exception>
    /// <exception cref="JsonRpcException">The call has failed.</exception>
    public async Task<ContractAnswer> CallAsync(string method, JsonElement? parameters, int maxValues, TimeSpan maxTime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (IsForPersons(method))
        {
            throw new MelodyDeviceException($"Only a person can erase a disk or install the system on one, so '{method}' cannot be called by its name.",
                $"Ask the person who has the machine to run 'melody setup --device {Name}' at a terminal. It shows the disks, and asks for the name of the one to erase.");
        }
        if (ChangesSettings(method))
        {
            throw new MelodyDeviceException($"Settings can only be read by the name of a method, and '{method}' does not read them. A change has to be followed to its end, or it goes back by itself.",
                "Use 'melody settings set' or 'melody settings undo'.");
        }
        (string contract, int version) = ParseMethodName(method);
        ContractDescription description = await DescribeAsync(contract, version, cancellationToken).ConfigureAwait(false);
        ContractMethod found = Array.Find(description.Methods, candidate => candidate.Name == method) ?? throw new MelodyDeviceException(
            $"{contract} {description.Version} has no method '{method[(method.IndexOf('/') + 1)..]}'. It has: {string.Join(", ", description.Methods.Select(static method => method.Name[(method.Name.IndexOf('/') + 1)..]))}.",
            $"'melody contracts {contract}' shows the parameters of each method.");

        // A stream only gives what is there. So everything else that does not say that it only reads can change something.
        bool canChange = found is { IsIdempotent: false, Kind: not ContractMethodKind.Stream };
        LogPosition? before = null;
        if (canChange)
        {
            await ClaimAsync(cancellationToken).ConfigureAwait(false);
            before = await GetLogPositionAsync(cancellationToken).ConfigureAwait(false);
        }

        JsonRpcDynamicClient client = OpenDynamic(contract, version);
        var dynamicMethod = new JsonRpcDynamicMethod(found.Name) { IsIdempotent = found.IsIdempotent, Deadline = found.DeadlineSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null };
        switch (found.Kind)
        {
            case ContractMethodKind.OneWay:
                await client.SendOneWayAsync(dynamicMethod, parameters, cancellationToken).ConfigureAwait(false);
                return new ContractAnswer([], false, await ReadMessagesAsync().ConfigureAwait(false));
            case ContractMethodKind.Call:
                JsonElement answer = await client.CallAsync(dynamicMethod, parameters, cancellationToken).ConfigureAwait(false);
                return new ContractAnswer([answer], false, await ReadMessagesAsync().ConfigureAwait(false));
        }

        var values = new List<JsonElement>();
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(maxTime);
        try
        {
            await foreach (JsonElement value in client.StreamAsync(dynamicMethod, parameters, time.Token).ConfigureAwait(false))
            {
                if (values.Count == maxValues) return new ContractAnswer([.. values], true, []);
                values.Add(value);
            }
            return new ContractAnswer([.. values], false, []);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ContractAnswer([.. values], true, []);
        }

        async Task<LogEntry[]> ReadMessagesAsync()
        {
            if (before is null) return [];
            try
            {
                ContractInfo[] contracts = await Open<IServices>().ListContractsAsync(cancellationToken).ConfigureAwait(false);
                return Array.Find(contracts, info => info.Name == contract) is { } info ? await ReadNewMessagesAsync(info.Provider, before, cancellationToken).ConfigureAwait(false) : [];
            }
            catch (JsonRpcException)
            {
                return []; // The method has worked. It may have stopped the machine.
            }
        }
    }

    /// <summary>
    /// Finds out whether a method erases a disk or writes a system on one. Only the letters count, in any case, and what is around the names does not matter: another version of the contract, or a spelling
    /// that a later machine may accept, is no way around it.
    /// </summary>
    internal static bool IsForPersons(string method)
    {
        string letters = GetLetters(method);
        return (letters.Contains("melodystorage", StringComparison.Ordinal) && letters.Contains("preparedisk", StringComparison.Ordinal))
            || ((letters.Contains("melodyupdate", StringComparison.Ordinal) || letters.Contains("melodypackages", StringComparison.Ordinal)) && letters.Contains("installtodisk", StringComparison.Ordinal));
    }

    /// <summary>
    /// Finds out whether a method changes settings, asks for a change or answers such a question: every method of <c>melody.settings</c> that is not known to read, and the setter of older machines.
    /// Recognize the contract as in <see cref="IsForPersons"/>. Only the exact names of the methods that read are allowed.
    /// </summary>
    internal static bool ChangesSettings(string method)
    {
        int slash = method.IndexOf('/');
        if (slash < 0) return false;
        string contract = GetLetters(method[..slash]), name = method[(slash + 1)..];

        // The last letter is the one of a version, as in melody.settings.v2.
        if (contract is "melodyservices" or "melodyservicesv") return GetLetters(name).Contains("changesetting", StringComparison.Ordinal);
        return contract is "melodysettings" or "melodysettingsv" && name is not ("list" or "describe" or "search" or "watch" or "getHistory" or "check" or "preview" or "watchProposals" or "getProposal" or "watchChange");
    }

    private static string GetLetters(string text) => string.Concat(text.Where(char.IsAsciiLetter)).ToLowerInvariant();

    /// <summary>Gets the contract of a method: <c>sample.clock.v2/setTime</c> belongs to <c>sample.clock</c> 2.</summary>
    internal static (string Contract, int Version) ParseMethodName(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        int slash = method.IndexOf('/');
        if (slash <= 0 || slash == method.Length - 1) throw new MelodyDeviceException($"'{method}' is not the name of a method.", "It has the contract and the method, such as melody.services/list. 'melody contracts' lists the contracts.");
        return ParseContractName(method[..slash]);
    }

    /// <summary>Gets the major version that is in the name of a contract: <c>sample.clock.v2</c> is <c>sample.clock</c> 2.</summary>
    /// <param name="contract">The name.</param>
    /// <returns>The name without the version, and the version. It is 1 when the name has none.</returns>
    public static (string Contract, int Version) ParseContractName(string contract)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        int dot = contract.LastIndexOf(".v", StringComparison.Ordinal);
        return dot > 0 && int.TryParse(contract.AsSpan(dot + 2), System.Globalization.NumberStyles.None, null, out int version) && version > 1 ? (contract[..dot], version) : (contract, 1);
    }

    private static ContractMethod ReadMethod(JsonElement method)
    {
        ContractMethodKind kind = IsTrue(method, "x-stream") ? ContractMethodKind.Stream : IsTrue(method, "x-one-way") ? ContractMethodKind.OneWay : ContractMethodKind.Call;
        JsonElement? result = method.TryGetProperty("result", out JsonElement described) && described.GetProperty("schema") is var schema && !(schema.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.String && type.ValueEquals("null")) ? schema : null;
        return new ContractMethod(method.GetProperty("name").GetString()!, kind, GetText(method, "description"),
            method.TryGetProperty("x-permission", out JsonElement permission) ? permission.GetProperty("name").GetString() : null, IsTrue(method, "x-idempotent"),
            method.TryGetProperty("x-deadline-seconds", out JsonElement deadline) ? deadline.GetDouble() : null,
            [.. method.GetProperty("params").EnumerateArray().Select(static parameter => new ContractParameter(parameter.GetProperty("name").GetString()!, IsTrue(parameter, "required"), GetText(parameter, "description"), parameter.GetProperty("schema")))],
            result);
    }

    private static bool IsTrue(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;

    private static string? GetText(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) ? value.GetString() : null;
}
