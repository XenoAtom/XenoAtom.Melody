// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes System start the service only when a condition is true, for example <c>time.synchronized</c>. Use it only when the service cannot do anything before: a call to
/// another service waits by itself until that one runs.
/// </summary>
/// <param name="condition">The condition. Another service sets it, see <see cref="SetsConditionAttribute"/>.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class WaitForAttribute(string condition) : Attribute
{
    /// <summary>Gets the condition.</summary>
    public string Condition { get; } = condition;
}
