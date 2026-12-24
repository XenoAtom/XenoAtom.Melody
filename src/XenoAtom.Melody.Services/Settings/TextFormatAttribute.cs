// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>Says what the text of a setting must look like, or each text of a list. The service gets the text in the usual spelling of the format.</summary>
/// <param name="format">The format.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class TextFormatAttribute([JsonRpcSchemaKeyword("x-format", Target = JsonRpcSchemaTarget.Text)] TextFormat format) : Attribute
{
    /// <summary>Gets the format.</summary>
    public TextFormat Format { get; } = format;
}
