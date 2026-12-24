// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>What an image declares with <see cref="TargetAttribute"/>, <see cref="GrantAttribute"/>, <see cref="SettingAttribute"/> and <see cref="TrustedOwnerAttribute"/>. <see cref="BootPlanBuilder"/> checks it.</summary>
public sealed record ImageDeclaration
{
    /// <summary>Gets the targets. Several ones with the same name add up.</summary>
    public ImageTarget[] Targets { get; init; } = [];

    /// <summary>Gets what each service can get at most.</summary>
    public ServiceRule[] Grants { get; init; } = [];

    /// <summary>Gets the values for the settings of the services. When there are several ones for the same path, the last one counts.</summary>
    public ImageSetting[] Settings { get; init; } = [];

    /// <summary>Gets from whom the machine accepts packages and other images.</summary>
    public ImageTrust Trust { get; init; } = new();

    /// <summary>Gets whether the image has a <see cref="DevelopmentImageAttribute"/>.</summary>
    public bool IsDevelopment { get; init; }

    /// <summary>Adds the declaration of an image that extends this one.</summary>
    /// <param name="extension">The declaration to add.</param>
    /// <returns>Both together.</returns>
    public ImageDeclaration Add(ImageDeclaration extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        return new ImageDeclaration
        {
            Targets = [.. Targets, .. extension.Targets],
            Grants = [.. Grants, .. extension.Grants],
            Settings = [.. Settings, .. extension.Settings],
            Trust = Trust.Add(extension.Trust),
            IsDevelopment = IsDevelopment || extension.IsDevelopment,
        };
    }
}

/// <summary>The content of a <see cref="SettingAttribute"/>.</summary>
/// <param name="Group">The name of the group of settings.</param>
/// <param name="Path">The path of the setting in the group.</param>
/// <param name="Text">The value as a text.</param>
public sealed record ImageSetting(string Group, string Path, string Text);

/// <summary>The content of a <see cref="TargetAttribute"/>.</summary>
/// <param name="Name">The name of the target.</param>
/// <param name="Services">The ids of the services.</param>
public sealed record ImageTarget(string Name, string[] Services)
{
    /// <summary>Gets the names of the targets whose services belong to this one too.</summary>
    public string[] Includes { get; init; } = [];

    /// <summary>Gets the ids of the services that the target cannot be without.</summary>
    public string[] Required { get; init; } = [];

    /// <summary>Gets whether the machine starts this target by default.</summary>
    public bool IsDefault { get; init; }
}
