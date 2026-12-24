// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>Says what the keys of a dictionary must look like. The service gets them in the usual spelling of the format, so two spellings of one key never meet.</summary>
/// <param name="format">The format.</param>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class KeyFormatAttribute([JsonRpcSchemaKeyword("x-key-format", Target = JsonRpcSchemaTarget.Keys)] TextFormat format) : Attribute
{
    /// <summary>Gets the format.</summary>
    public TextFormat Format { get; } = format;
}
