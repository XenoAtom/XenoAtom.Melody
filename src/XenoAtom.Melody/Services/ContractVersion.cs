// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Services;

/// <summary>The version of a contract, such as <c>1.3</c>.</summary>
/// <param name="Major">Two major versions are two different contracts.</param>
/// <param name="Minor">A higher one has more, and an older client can still use it.</param>
[JsonConverter(typeof(ContractVersionConverter))]
public readonly record struct ContractVersion(int Major, int Minor)
{
    /// <summary>Gets whether a service with this version can answer a client that was compiled with another one.</summary>
    /// <param name="client">The version of the client.</param>
    /// <returns><see langword="true"/> if the major version is the same, and the service has at least the minor version of the client.</returns>
    public bool CanServe(ContractVersion client) => Major == client.Major && Minor >= client.Minor;

    /// <summary>Reads a version.</summary>
    /// <param name="text">The text, such as <c>1.3</c>.</param>
    /// <param name="version">The version.</param>
    /// <returns><see langword="false"/> if the text is not a version.</returns>
    public static bool TryParse(string? text, out ContractVersion version)
    {
        version = default;
        int dot = text is null ? -1 : text.IndexOf('.');
        if (dot < 0 || !int.TryParse(text!.Substring(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out int major)
            || !int.TryParse(text.Substring(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int minor)) return false;
        version = new ContractVersion(major, minor);
        return major > 0;
    }

    /// <summary>Gets the text, such as <c>1.3</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => string.Format(CultureInfo.InvariantCulture, "{0}.{1}", Major, Minor);
}

/// <summary>Writes a version as a text.</summary>
internal sealed class ContractVersionConverter : JsonConverter<ContractVersion>
{
    public override ContractVersion Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && ContractVersion.TryParse(reader.GetString(), out ContractVersion version) ? version : throw new JsonException("The version of a contract is a text such as \"1.0\".");

    public override void Write(Utf8JsonWriter writer, ContractVersion value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
}
