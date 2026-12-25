// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Probe;

/// <summary>Does what a bad service does, for the tests of the limits. The image lets it only show something, and ask a person for other settings.</summary>
[MelodyContract("test.probe", 1, Json = typeof(ProbeJson))]
public interface IProbe
{
    /// <summary>Gets what the kernel says about the process.</summary>
    [Idempotent]
    Task<ProbeProcess> GetProcessAsync(CancellationToken cancellationToken = default);

    /// <summary>Tells which build of the service answers, and with which settings.</summary>
    [Idempotent]
    Task<ProbeVersion> GetVersionAsync(CancellationToken cancellationToken = default);

    /// <summary>Tries something that needs a grant. See <see cref="ProbeActions"/>.</summary>
    /// <param name="action">What to try, such as <c>read</c>.</param>
    /// <param name="argument">With what, such as a path.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns><c>allowed</c>, or <c>refused: </c> with the reason.</returns>
    Task<string> TryAsync(string action, string argument = "", CancellationToken cancellationToken = default);

    /// <summary>Asks a person to allow a change of settings, and follows it to its end.</summary>
    /// <param name="group">The name of the group.</param>
    /// <param name="edit">The change.</param>
    /// <param name="cancellationToken">Ends the stream. The question stays.</param>
    /// <returns>What the probe learns, from the question to the end of the change.</returns>
    IAsyncEnumerable<SettingsChange> AskAsync(string group, SettingEdit edit, CancellationToken cancellationToken = default);

    /// <summary>Does something that ends the process, or hangs it. There is no answer.</summary>
    /// <param name="how">What to do. See <c>ProbeService</c>.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    [OneWay]
    Task FailAsync(string how, CancellationToken cancellationToken = default);

    /// <summary>Logs numbered messages.</summary>
    /// <param name="text">What each message begins with. A space and its number follow.</param>
    /// <param name="first">The first number.</param>
    /// <param name="count">How many messages.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    Task LogAsync(string text, int first, int count, CancellationToken cancellationToken = default);

    /// <summary>Shows a surface with one color, which comes to the front.</summary>
    /// <param name="color">The color, as <c>0xRRGGBB</c>.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns>A task that ends when the image is on its way to the display.</returns>
    Task ShowAsync(int color, CancellationToken cancellationToken = default);

    /// <summary>Chooses the cursor over the surface.</summary>
    /// <param name="shape">The shape.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns>A task that ends when the cursor is on its way to the display.</returns>
    Task SetCursorAsync(CursorShape shape, CancellationToken cancellationToken = default);

    /// <summary>Gives the surface a cursor of its own.</summary>
    /// <param name="image">The cursor.</param>
    /// <param name="cancellationToken">Ends the call.</param>
    /// <returns>A task that ends when the cursor is on its way to the display.</returns>
    Task SetCursorImageAsync(CursorImage image, CancellationToken cancellationToken = default);

    /// <summary>Ends the surface.</summary>
    Task HideAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets what the surface got since the last call.</summary>
    Task<SurfaceEvent[]> GetEventsAsync(CancellationToken cancellationToken = default);
}

/// <summary>What the kernel says about a process.</summary>
/// <param name="ProcessId">The id of the process.</param>
/// <param name="Status">The text of <c>/proc/self/status</c>.</param>
/// <param name="Descriptors">The number of each open file and what it is, such as <c>3 socket:[42]</c>.</param>
/// <param name="Environment">The names of the environment variables.</param>
public sealed record ProbeProcess(int ProcessId, string Status, string[] Descriptors, string[] Environment);

/// <summary>A build of the service.</summary>
/// <param name="Text">A text in the assembly of the service.</param>
/// <param name="SharedModule">The id of the build of <c>XenoAtom.Melody.Services.dll</c> that .NET has loaded. The shared framework has this assembly too.</param>
/// <param name="Label">The setting <c>label</c>, as this process has it.</param>
public sealed record ProbeVersion(string Text, Guid SharedModule, string? Label);

/// <summary>The JSON of <see cref="IProbe"/> and of the probe with grants.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProbeProcess))]
[JsonSerializable(typeof(ProbeVersion))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(SurfaceEvent[]))]
[JsonSerializable(typeof(CursorShape))]
[JsonSerializable(typeof(CursorImage))]
[JsonSerializable(typeof(ProbePicture))]
[JsonSerializable(typeof(SettingEdit))]
[JsonSerializable(typeof(SettingsChange))]
[JsonSerializable(typeof(SettingProblem[]))]
[JsonSerializable(typeof(VaultState))]
public sealed partial class ProbeJson : JsonSerializerContext;
