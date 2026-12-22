// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Asks for a private directory that stays when the service starts again and when it is updated: <see cref="ServiceContext.StateDirectory"/>.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class UseStateDirectoryAttribute : Attribute;
