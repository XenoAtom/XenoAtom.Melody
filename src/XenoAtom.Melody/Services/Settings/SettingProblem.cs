// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Something that is wrong with the values of a group of settings.</summary>
/// <param name="Path">Where it is, such as <c>cards/52:54:00:12:34:56/gateway</c>. Empty when it is about the whole group.</param>
/// <param name="Text">What is wrong, in a sentence for a person. It does not repeat the value, which can be private.</param>
public sealed record SettingProblem(string Path, string Text)
{
    /// <summary>Gets the path and the text.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => Path.Length == 0 ? Text : $"{Path}: {Text}";
}
