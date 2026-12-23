// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes an image, and each one that extends it, a development image: a PC can have full access to its machines. Only there can a grant have <c>Contracts = ["*"]</c>, and only there do
/// permissions of the level <see cref="PermissionLevel.Development"/> exist.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DevelopmentImageAttribute : Attribute;
