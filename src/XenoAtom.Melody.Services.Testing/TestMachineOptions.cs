// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>What a <see cref="TestMachine"/> gives to its service.</summary>
public sealed class TestMachineOptions
{
    /// <summary>Gets the services that the service calls: objects that implement their contracts.</summary>
    public IReadOnlyList<object> Provide { get; init; } = [];

    /// <summary>Gets <see cref="ServiceContext.Version"/>.</summary>
    public string Version { get; init; } = "1.0.0";

    /// <summary>Gets <see cref="ServiceContext.IsDevelopment"/>. The default is <see langword="true"/>.</summary>
    public bool IsDevelopment { get; init; } = true;

    /// <summary>Gets the clock of the service, or <see langword="null"/> for the real one. Its timers fire on the thread of the service, soon after the test has moved the time.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Gets <see cref="ServiceContext.ImageTime"/>. The default is 1970.</summary>
    public DateTimeOffset ImageTime { get; init; } = DateTimeOffset.UnixEpoch;

    /// <summary>Gets <see cref="ServiceContext.StateDirectory"/>, or <see langword="null"/> for an empty directory that the machine deletes at its end.</summary>
    public string? StateDirectory { get; init; }

    /// <summary>Gets what <see cref="ServiceContext.GetSetting"/> finds, by the name of the setting. The others have their default.</summary>
    public IReadOnlyDictionary<string, string> Settings { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets the settings of the service: records with a <see cref="MelodySettingsAttribute"/> that its constructor has. For the others, the service gets a record with the defaults.
    /// The machine checks them as System does, and the service gets each text in the usual spelling of its format.
    /// </summary>
    public IReadOnlyList<object> Groups { get; init; } = [];

    /// <summary>Gets what <see cref="ServiceContext.TakeDescriptor"/> finds, by name. The machine owns the descriptors.</summary>
    public IReadOnlyDictionary<string, OwnedFd> Descriptors { get; init; } = new Dictionary<string, OwnedFd>();

    /// <summary>
    /// Gets where the messages of the service go, line by line, or <see langword="null"/> for the output of the test. Those are its log, unless the test has started <c>XenoAtom.Logging</c> itself,
    /// and unexpected exceptions with their stack.
    /// </summary>
    public Action<string>? Output { get; init; }
}
