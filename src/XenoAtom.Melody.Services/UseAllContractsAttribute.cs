// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Asks for all contracts of the machine with all their permissions, for a service that passes the calls of others on. Only a development image can grant it, with <c>Contracts = ["*"]</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class UseAllContractsAttribute : Attribute;
