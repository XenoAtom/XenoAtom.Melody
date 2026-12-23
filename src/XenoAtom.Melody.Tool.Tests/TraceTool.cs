// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The real <c>dotnet-trace</c>, from the package that the build has downloaded.</summary>
internal static class TraceTool
{
    /// <summary>Gets its assembly, for <c>dotnet exec</c>.</summary>
    internal static string Path { get; } = typeof(TraceTool).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(static item => item.Key == "DotnetTrace").Value!;
}
