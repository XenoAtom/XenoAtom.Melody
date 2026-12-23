// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Allows the service to set a condition of the machine with <see cref="ServiceContext.SetConditionAsync"/>. Other services can wait for it, see <see cref="WaitForAttribute"/>.</summary>
/// <param name="condition">The condition, for example <c>clock.synchronized</c>. See <see cref="ServiceName.IsValid"/>.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class SetsConditionAttribute(string condition) : Attribute
{
    /// <summary>Gets the condition.</summary>
    public string Condition { get; } = condition;
}
