// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// A password in the settings of a service. A person types it, System keeps it in a file of its own, and only the service of the image that has the right gets the text, at its start. Everybody else sees
/// only whether there is one.
/// </summary>
/// <remarks>
/// <para>The property is nullable and has no other default than <see langword="null"/>, which means that nobody has set a password: <c>public Secret? Password { get; init; }</c>. The image and the kernel command
/// line cannot set it. <see cref="BelongsToAttribute"/> says what the password is for. The image has to approve the service with <c>Secrets = true</c> in its <c>[assembly: Grant]</c>.</para>
/// <para>Only <see cref="Reveal"/> gives the text. So a line in the log, the message of an exception or JSON does not have it by mistake. This does not protect the memory of the service: whoever can read that, or a dump
/// of it, can read the password too. Call <see cref="Reveal"/> only where the text is needed, and do not keep the result.</para>
/// <para>In <see cref="ICheckSettings.Check"/>, the text is not known. The method has to accept a password that <see cref="IsLost"/>, because otherwise the other values of the group do not count either.</para>
/// <para>A version of the service that was deployed from the PC gets no password, because the PC can read its memory. <see cref="IsLost"/> is <see langword="true"/> there.</para>
/// </remarks>
[JsonConverter(typeof(SecretConverter)), JsonRpcSchemaString(IsWriteOnly = true), SecretSetting(true), DebuggerDisplay(SecretConverter.Shown)]
public sealed class Secret
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string? _text;

    /// <summary>Creates a password, for example in a test of a service. In a real service, only System gives one.</summary>
    /// <param name="text">The text.</param>
    /// <exception cref="ArgumentException">The text is empty.</exception>
    public Secret(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        _text = text;
    }

    private Secret(bool isLost) => IsLost = isLost;

    /// <summary>A password that somebody has set, and whose text is not here.</summary>
    internal static Secret Hidden { get; } = new(isLost: false);

    /// <summary>Gets a password that somebody has set, and that cannot be used any more, for a test of what a service does then. See <see cref="IsLost"/>.</summary>
    public static Secret Lost { get; } = new(isLost: true);

    /// <summary>
    /// Gets whether somebody has set a password that System cannot give to the service, for example because its file is damaged, or because the kernel command line has changed what the password belongs to. This is not
    /// the same as no password: the service must not go on as if nobody had ever set one. A person has to type it again. An entry of a dictionary with such a password does not reach the service at all.
    /// </summary>
    public bool IsLost { get; }

    /// <summary>Gets the text.</summary>
    /// <returns>The text, which has at least one character.</returns>
    /// <exception cref="InvalidOperationException">The text is not known: <see cref="IsLost"/> is <see langword="true"/>, or <see cref="ICheckSettings.Check"/> runs.</exception>
    public string Reveal() => _text ?? throw new InvalidOperationException(IsLost ? "This password is lost, so a person has to set it again. The settings of the service say why." : "The text of a password is known only after the start of the service, and not while its settings are checked.");

    /// <summary>Gets a text without the password.</summary>
    /// <returns>Always <c>(secret)</c>.</returns>
    public override string ToString() => SecretConverter.Shown;
}

/// <summary>Marks the type of a setting that is a password. The schema has it as a keyword.</summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class SecretSettingAttribute([JsonRpcSchemaKeyword("x-secret")] bool isSecret) : Attribute
{
    public bool IsSecret { get; } = isSecret;
}

/// <summary>Reads the <see cref="Secret"/> that System sends, and never writes a password. It is public only because the JSON code that the compiler generates in the project of a service creates it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SecretConverter : JsonConverter<Secret>
{
    /// <summary>What everybody can see.</summary>
    internal const string Shown = "(secret)";

    /// <inheritdoc/>
    /// <exception cref="JsonException">The value is neither a text nor the mark that stands for a password.</exception>
    public override Secret Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // The start of the service has the text. A check has only a mark.
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 } text) return new Secret(text);
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        return SecretReference.TryRead(document.RootElement, out _, out bool isUsable) ? isUsable ? Secret.Hidden : Secret.Lost : throw new JsonException("This is not a password.");
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, Secret value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(Shown);
    }
}

/// <summary>Writes the text of a password, only for the test machine: it is System there, and gives the service what the test has.</summary>
internal sealed class SecretTextConverter : JsonConverter<Secret>
{
    public override Secret Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, Secret value, JsonSerializerOptions options)
    {
        if (value.IsLost) SecretReference.CreateMark(isUsable: false).WriteTo(writer, options);
        else writer.WriteStringValue(value.Reveal());
    }
}
