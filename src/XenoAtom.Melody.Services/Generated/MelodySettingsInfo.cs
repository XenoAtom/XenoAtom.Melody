// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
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

    /// <summary>Writes the record with all its values, for a test.</summary>
    internal abstract string Write(object settings);

    /// <summary>Writes the record that a service gets when nobody has set anything, for a test.</summary>
    internal abstract string WriteDefault();
}

/// <summary>For generated code: reads a group of settings, without reflection.</summary>
/// <typeparam name="T">The record with the <see cref="MelodySettingsAttribute"/>.</typeparam>
/// <param name="name">The name of the group.</param>
/// <param name="context">The JSON context of the record.</param>
public sealed class MelodySettingsInfo<T>(string name, JsonSerializerContext context) : MelodySettingsInfo(name) where T : class
{
    private readonly JsonSerializerOptions _options = JsonRpcTypes.ForRequests(context);

    internal override Type Type => typeof(T);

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

    internal override SettingProblem[] Check(string json)
    {
        T settings = Read(json);
        if (settings is not ICheckSettings check) return [];
        var problems = new SettingProblems();
        check.Check(problems);
        return problems.ToArray();
    }

    internal override string Write(object settings) => JsonSerializer.Serialize((T)settings, JsonRpcTypes.Get<T>(_options));

    internal override string WriteDefault() => Write(Read("{}"));
}
