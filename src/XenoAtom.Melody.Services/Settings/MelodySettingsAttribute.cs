// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Makes a record a group of settings: what somebody can set from outside of a service, such as the address of a server. The service gets the record as a parameter of its constructor.
/// </summary>
/// <param name="name">The name of the group: the id of the service, such as <c>sample.clock</c>, or this id and one more word, such as <c>sample.clock.display</c>.</param>
/// <param name="risk">What a change can break.</param>
/// <remarks>
/// <para>What is changed together belongs into one group. The initial value of a property is its default, so the service also starts when nobody has set anything.</para>
/// <para>The comments of the record and of its properties are the texts that a person sees. The build writes them into <c>service.json</c>, together with the types and the limits.
/// A property without a comment is an error.</para>
/// <para>A service gets its settings at its start. After a change it starts again, unless the group is live (<see cref="IsLive"/>) or the service has made the change itself with
/// <see cref="ServiceContext.ChangeSettingsAsync"/>. Never put a secret in an ordinary setting: a client with <c>melody.settings/read</c> can read the values of all services. Only the type <see cref="Secret"/>
/// hides its value.</para>
/// </remarks>
/// <example>
/// <code>
/// /// &lt;summary&gt;How the clock looks.&lt;/summary&gt;
/// [MelodySettings("sample.clock", SettingRisk.None, Json = typeof(ClockSettingsJson))]
/// internal sealed record ClockSettings
/// {
///     /// &lt;summary&gt;The servers that know the time.&lt;/summary&gt;
///     [MaxCount(4), TextFormat(TextFormat.HostAndPort)]
///     public string[] Servers { get; init; } = [];
/// }
///
/// [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
/// [JsonSerializable(typeof(ClockSettings))]
/// internal sealed partial class ClockSettingsJson : JsonSerializerContext;
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MelodySettingsAttribute(string name, [JsonRpcSchemaKeyword("x-risk")] SettingRisk risk) : JsonRpcSchemaAttribute(name)
{
    /// <summary>Gets what a change can break.</summary>
    public SettingRisk Risk { get; } = risk;

    /// <summary>Gets whether the service uses other values while it runs, without a new start. Its class then has to implement <see cref="IUseSettings{T}"/>.</summary>
    [JsonRpcSchemaKeyword("x-live")]
    public bool IsLive { get; init; }
}
