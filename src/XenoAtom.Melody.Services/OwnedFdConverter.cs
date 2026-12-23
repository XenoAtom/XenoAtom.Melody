// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

[assembly: JsonRpcAttachment(typeof(OwnedFd), typeof(OwnedFdConverter))]

namespace XenoAtom.Melody.Services;

/// <summary>
/// Writes a descriptor as its position in the message, <c>{"$fd":0}</c>. The descriptor itself travels beside the JSON. A contract that uses <see cref="OwnedFd"/> needs only
/// <see cref="JsonRpcContractAttribute.MaxAttachments"/>, and not this class.
/// </summary>
public sealed class OwnedFdConverter : JsonConverter<OwnedFd>
{
    /// <inheritdoc />
    public override OwnedFd Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject || !reader.Read() || reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals("$fd"u8) ||
            !reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out int index) || !reader.Read() || reader.TokenType != JsonTokenType.EndObject)
        {
            throw new JsonException("""A descriptor is written as {"$fd":0}.""");
        }
        return JsonRpcAttachments.Take<OwnedFd>(index);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, OwnedFd value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);

        // Here only this call fails. The transport would find it later, and then the whole connection ends.
        ObjectDisposedException.ThrowIf(value.IsClosed, value);
        writer.WriteStartObject();
        writer.WriteNumber("$fd"u8, JsonRpcAttachments.Add(value));
        writer.WriteEndObject();
    }
}
