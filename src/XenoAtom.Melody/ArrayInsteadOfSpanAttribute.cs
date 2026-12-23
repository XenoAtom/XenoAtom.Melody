// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody;

/// <summary>
/// Marks an async method that uses an array where a <see cref="Span{T}"/> would be natural, to find it again later.
/// </summary>
/// <remarks>
/// The compiler of SDK 11.0.101 does not report a span that is used after an <c>await</c> with runtime async, and the content of the span is lost
/// (<see href="https://github.com/dotnet/roslyn/issues/86469"/>). Once it is corrected, these methods can use spans and this attribute can go.
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ArrayInsteadOfSpanAttribute : Attribute;
