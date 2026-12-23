// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;

namespace XenoAtom.Melody.Services;

/// <summary>The name of a file by its content: its SHA-256, as 64 hexadecimal digits in lower case. A text that is one is also safe as the name of a file.</summary>
public static class FileHash
{
    /// <summary>Gets whether a text is the SHA-256 of something.</summary>
    /// <param name="sha256">The text.</param>
    /// <returns>Whether it has 64 hexadecimal digits in lower case.</returns>
    public static bool IsValid(string? sha256) => sha256?.Length == SHA256.HashSizeInBytes * 2 && sha256.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
}
