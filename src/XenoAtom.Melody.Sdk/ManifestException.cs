// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;

namespace XenoAtom.Melody.Services.Build;

/// <summary>A mistake in the project of a service.</summary>
/// <param name="code">The code of the error, such as <c>MEL101</c>.</param>
/// <param name="message">What is wrong, and how to correct it.</param>
internal sealed class ManifestException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
