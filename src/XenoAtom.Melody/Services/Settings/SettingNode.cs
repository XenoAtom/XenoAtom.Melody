// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Text.Json;

namespace XenoAtom.Melody.Services;

/// <summary>What kind of value a <see cref="SettingNode"/> has.</summary>
internal enum SettingShape
{
    Boolean,
    Integer,

    /// <summary>A number that can have a fraction.</summary>
    Number,
    Text,

    /// <summary>One of several names: an enum in C#.</summary>
    Choice,

    /// <summary>A password. Its value is a <see cref="SecretReference"/>, and never the text.</summary>
    Secret,

    /// <summary>Several values of a simple type.</summary>
    List,

    /// <summary>Entries by their key. Each one is a record.</summary>
    Dictionary,

    /// <summary>The group itself, or an entry of a dictionary.</summary>
    Record,
}

/// <summary>A part of a <see cref="SettingsSchema"/>: the group, a setting, a value of a list, or an entry of a dictionary.</summary>
/// <param name="shape">The kind of value.</param>
/// <param name="description">What it is, for a person. Empty for the values of a list.</param>
internal sealed class SettingNode(SettingShape shape, string description)
{
    /// <summary>The formats of whole numbers.</summary>
    internal const string SByte = "int8", Byte = "uint8", Int16 = "int16", UInt16 = "uint16", Int32 = "int32", UInt32 = "uint32", Int64 = "int64", UInt64 = "uint64";

    /// <summary>The formats of numbers that can have a fraction.</summary>
    internal const string Single = "float", Double = "double", Decimal = "decimal";

    public SettingShape Shape { get; } = shape;

    public string Description { get; } = description;

    public bool CanBeNull { get; init; }

    /// <summary>Gets the type in C# of a number, such as <see cref="Int32"/>. Other values have none.</summary>
    public string? NumberFormat { get; init; }

    /// <summary>Gets the limits of a number, as in the schema.</summary>
    public JsonElement? Minimum { get; init; }

    public JsonElement? Maximum { get; init; }

    /// <summary>Gets the limits for the length of a text or of a password, in Unicode characters.</summary>
    public int? MinLength { get; init; }

    public int? MaxLength { get; init; }

    /// <summary>Gets how many values a list or a dictionary can have.</summary>
    public int? MaxCount { get; init; }

    /// <summary>Gets the format of a text.</summary>
    public TextFormat? Format { get; init; }

    /// <summary>Gets the format of the keys of a dictionary.</summary>
    public TextFormat? KeyFormat { get; init; }

    /// <summary>Gets the possible names of a choice.</summary>
    public SettingChoice[] Choices { get; init; } = [];

    /// <summary>Gets what a list or a dictionary contains.</summary>
    public SettingNode? Element { get; init; }

    /// <summary>Gets the members of a record.</summary>
    public SettingMember[] Members { get; init; } = [];

    /// <summary>Finds a member of a record.</summary>
    public SettingMember? Find(string name) => Array.Find(Members, member => member.Name == name);
}

/// <summary>One of the names of a choice.</summary>
internal sealed record SettingChoice(string Name, string Description);

/// <summary>A member of a record.</summary>
/// <param name="Name">The name in JSON.</param>
/// <param name="Type">Its values.</param>
/// <param name="Default">The value when nobody sets one, or <see langword="null"/> when somebody has to. Only a member of an entry can be required.</param>
internal sealed record SettingMember(string Name, SettingNode Type, JsonElement? Default)
{
    public bool IsRequired => Default is null;

    /// <summary>Gets the name of the newer setting that replaces this one, or <see langword="null"/>. Only a setting itself can be replaced, not a member of an entry, and the newer one is never replaced too.</summary>
    public string? ReplacedBy { get; init; }

    /// <summary>Gets the names of the members beside a password that say what it is for, such as the name of a network. When one of them changes, the password does not count any more.</summary>
    public string[] BelongsTo { get; init; } = [];
}
