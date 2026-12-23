// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Runtime;

/// <summary>Paths for code that accepts no symbolic links.</summary>
internal static class HostPath
{
    /// <summary>
    /// Gets the full path. On macOS, <c>/var</c>, <c>/tmp</c> and <c>/etc</c> are links into <c>/private</c>, and all temporary files are below them. They belong to the read-only volume of
    /// the system, so nobody can point them elsewhere, and the result has their target. Any other link stays in the path.
    /// </summary>
    internal static string GetFullPath(string path) => OperatingSystem.IsMacOS() ? ReplaceLinksOfMacOS(Path.GetFullPath(path)) : Path.GetFullPath(path);

    internal static string ReplaceLinksOfMacOS(string fullPath) => fullPath.Split('/', 3) is ["", "var" or "tmp" or "etc", ..] ? "/private" + fullPath : fullPath;
}
