// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// What a version of a service has made of the old settings of a group. System asks once for the same values: neither the next start nor the return to earlier settings needs another conversion.
/// </summary>
/// <remarks>It stays small, because no edit can write an old setting. Only the sources and the history have them.</remarks>
internal sealed class ConvertedSettings
{
    private readonly Dictionary<(string Name, string Values), (JsonNode? Value, string? Problem)> _results = [];

    /// <summary>Finds the result of a conversion.</summary>
    /// <param name="conversion">The conversion.</param>
    /// <param name="value">The value of the newer setting.</param>
    /// <param name="problem">Why there is none, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> when no process has converted these values yet.</returns>
    internal bool TryGet(SettingConversion conversion, out JsonNode? value, out string? problem)
    {
        if (conversion.Problem is { } own)
        {
            (value, problem) = (null, own);
            return true;
        }
        bool isKnown = _results.TryGetValue((conversion.Name, conversion.Values), out (JsonNode? Value, string? Problem) result);
        (value, problem) = result;
        return isKnown;
    }

    /// <summary>Keeps what the service has answered, which can be anything. The first result for the same values stays, so an answer that comes too late changes nothing.</summary>
    internal void Add(SettingsSchema schema, SettingConversion conversion, string? answer)
    {
        string? problem = SettingsLayers.ReadConverted(schema, conversion.Name, answer, out JsonNode? value);
        _results.TryAdd((conversion.Name, conversion.Values), (value, problem));
    }

    /// <summary>Keeps why the service cannot convert values.</summary>
    /// <param name="conversion">The conversion.</param>
    /// <param name="problem">The reason, in a sentence without a value or a key.</param>
    /// <returns><see langword="false"/> when there is a result already.</returns>
    internal bool Fail(SettingConversion conversion, string problem) => _results.TryAdd((conversion.Name, conversion.Values), (null, problem));
}
