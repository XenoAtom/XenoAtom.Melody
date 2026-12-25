// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc.Generated;

namespace XenoAtom.Melody.Services.Generated;

/// <summary>For generated code: a group of settings in the constructor of a service.</summary>
public abstract class MelodySettingsInfo
{
    private protected MelodySettingsInfo(string name) => Name = name;

    /// <summary>Gets the name of the group.</summary>
    public string Name { get; }

    /// <summary>Gets the record with the <see cref="MelodySettingsAttribute"/>.</summary>
    internal abstract Type Type { get; }

    /// <summary>Runs <see cref="ICheckSettings.Check"/>.</summary>
    /// <param name="json">The values that System would give to the service.</param>
    /// <returns>What is wrong with them.</returns>
    /// <exception cref="InvalidOperationException">The values do not fit the record.</exception>
    internal abstract SettingProblem[] Check(string json);

    /// <summary>Runs <see cref="IReplaceSettings{T}.Replace"/>.</summary>
    /// <param name="json">The values of the old settings that one newer setting replaces.</param>
    /// <returns>The other settings of the result as a JSON object, or <see langword="null"/> when the group has no old settings.</returns>
    /// <exception cref="InvalidOperationException">The values do not fit the record, or there is no result.</exception>
    internal virtual string? Replace(string json) => null;

    /// <summary>Runs <see cref="IUseSettings{T}.UseSettingsAsync"/>.</summary>
    /// <param name="service">The service.</param>
    /// <param name="json">The values, with the texts of the passwords.</param>
    /// <param name="cancellationToken">Is cancelled when nobody waits any longer.</param>
    /// <returns>A task that ends when the service uses the values.</returns>
    /// <exception cref="InvalidOperationException">The values do not fit the record, or the service cannot use other ones while it runs.</exception>
    internal abstract Task UseAsync(object service, string json, CancellationToken cancellationToken);

    /// <summary>Writes the record with all its values and with the texts of its passwords, for a test.</summary>
    internal abstract string WriteWithSecrets(object settings);

    /// <summary>Adds the defaults of the settings that nobody has set, for a test. A password is only <c>(secret)</c>.</summary>
    /// <param name="json">The values that somebody has set.</param>
    internal abstract string AddDefaults(string json);
}

/// <summary>For generated code: reads a group of settings, without reflection.</summary>
/// <typeparam name="T">The record with the <see cref="MelodySettingsAttribute"/>.</typeparam>
/// <param name="name">The name of the group.</param>
/// <param name="context">The JSON context of the record.</param>
public class MelodySettingsInfo<T>(string name, JsonSerializerContext context) : MelodySettingsInfo(name) where T : class
{
    private readonly JsonSerializerOptions _options = JsonRpcTypes.ForRequests(context);
    private JsonSerializerOptions? _withSecrets;

    internal sealed override Type Type => typeof(T);

    /// <summary>Creates the record.</summary>
    /// <param name="json">The values that somebody has set. The others have their default.</param>
    /// <exception cref="InvalidOperationException">The values do not fit the record.</exception>
    internal T Read(string json)
    {
        try
        {
            if (JsonSerializer.Deserialize(json, JsonRpcTypes.Get<T>(_options)) is { } settings) return settings;
        }
        catch (JsonException)
        {
            // Its message goes into the log. It can have the key of an entry, which is nobody else's business.
        }
        throw new InvalidOperationException($"The values of the settings '{Name}' do not fit the record {typeof(T).Name}.");
    }

    internal sealed override SettingProblem[] Check(string json)
    {
        T settings = Read(json);
        if (settings is not ICheckSettings check) return [];
        var problems = new SettingProblems();
        check.Check(problems);
        return problems.ToArray();
    }

    internal sealed override Task UseAsync(object service, string json, CancellationToken cancellationToken) => service is IUseSettings<T> user
        ? user.UseSettingsAsync(Read(json), cancellationToken) : throw new InvalidOperationException($"The service cannot use other settings of '{Name}' while it runs. Its class does not implement {nameof(IUseSettings<>)}<{typeof(T).Name}>.");

    /// <summary>Writes the record. A password is only <c>(secret)</c>.</summary>
    internal string Write(T settings) => JsonSerializer.Serialize(settings, JsonRpcTypes.Get<T>(_options));

    internal sealed override string WriteWithSecrets(object settings)
    {
        // A converter of the options wins over the one of the type.
        _withSecrets ??= new JsonSerializerOptions(_options) { Converters = { new SecretTextConverter() } };
        return JsonSerializer.Serialize((T)settings, JsonRpcTypes.Get<T>(_withSecrets));
    }

    internal sealed override string AddDefaults(string json) => Write(Read(json));
}

/// <summary>For generated code: reads a group of settings with old ones that newer ones replace.</summary>
/// <typeparam name="T">The record with the <see cref="MelodySettingsAttribute"/>.</typeparam>
/// <param name="name">The name of the group.</param>
/// <param name="context">The JSON context of the record.</param>
public sealed class MelodyReplacedSettingsInfo<T>(string name, JsonSerializerContext context) : MelodySettingsInfo<T>(name, context) where T : class, IReplaceSettings<T>
{
    internal override string Replace(string json)
    {
        T settings = T.Replace(Read(json)) ?? throw new InvalidOperationException($"The conversion of the settings '{Name}' has no result.");

        // A result made with "old with { … }" still has the old values. Both together can be too large for one message.
        JsonObject result = JsonNode.Parse(Write(settings))!.AsObject();
        foreach ((string old, _) in JsonNode.Parse(json)!.AsObject()) result.Remove(old);
        return result.ToJsonString();
    }
}
