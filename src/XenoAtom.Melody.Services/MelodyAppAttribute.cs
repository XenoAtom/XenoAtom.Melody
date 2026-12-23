// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes a program an app: it offers nothing to others, uses the contracts that it opens with <see cref="MelodyClient.Open"/>, and may end when it has nothing more to do.
/// </summary>
/// <param name="id">The id, for example <c>sample.hello</c>. See <see cref="ServiceName.IsValid"/>.</param>
/// <remarks>What the app needs besides, such as a <see cref="UseDeviceAttribute"/>, is also an attribute of the assembly. The program calls <see cref="MelodyClient.ConnectAsync"/> first.</remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class MelodyAppAttribute(string id) : Attribute
{
    /// <summary>Gets the id of the app.</summary>
    public string Id { get; } = id;
}
