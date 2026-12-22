// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes a class a service. A project has one. It offers the contracts that the class implements, and uses those in the parameters of its constructor.
/// </summary>
/// <param name="id">The id, for example <c>sample.clock</c>. See <see cref="ServiceName.IsValid"/>.</param>
/// <remarks>
/// A parameter of the constructor can be a <see cref="ServiceContext"/>, a <see cref="TimeProvider"/>, a <see cref="MelodyClient"/> or a contract of another service.
/// A contract with a question mark, such as <c>ISettings?</c>, is <see langword="null"/> when the machine does not have it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MelodyServiceAttribute(string id) : Attribute
{
    /// <summary>Gets the id of the service.</summary>
    public string Id { get; } = id;

    /// <summary>Gets or sets when System starts the service. The default is <see cref="ServiceStart.Demand"/>.</summary>
    public ServiceStart Start { get; set; }
}
