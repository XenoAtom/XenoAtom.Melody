// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection.Metadata;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Build;
using AssemblyFile = XenoAtom.Melody.Services.Build.AssemblyFile;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>Reads the targets, the grants, the settings and the trust of an image from its compiled assembly, without loading it.</summary>
internal static class ImageDeclarationReader
{
    private const string Namespace = "XenoAtom.Melody.Services.";

    /// <summary>Reads one assembly. The declarations of the images that it extends are in assemblies of their own.</summary>
    /// <param name="path">The path of the assembly.</param>
    /// <exception cref="BadImageFormatException">The file is not a .NET assembly.</exception>
    internal static ImageDeclaration Read(string path)
    {
        using var file = new AssemblyFile(path);
        CustomAttributeHandleCollection attributes = file.Reader.GetAssemblyDefinition().GetCustomAttributes();
        return new ImageDeclaration
        {
            IsDevelopment = file.GetAttributes(attributes, $"{Namespace}{nameof(DevelopmentImageAttribute)}").Any(),
            Targets =
            [
                .. file.GetAttributes(attributes, $"{Namespace}{nameof(TargetAttribute)}").Select(static target => new ImageTarget(target.Get<string>(0), target.GetArray<string>(1))
                {
                    Includes = target.GetArray<string>(nameof(TargetAttribute.Includes)),
                    Required = target.GetArray<string>(nameof(TargetAttribute.Required)),
                    IsDefault = target.Get(nameof(TargetAttribute.IsDefault), false),
                }),
            ],
            Grants =
            [
                .. file.GetAttributes(attributes, $"{Namespace}{nameof(GrantAttribute)}").Select(static grant => new ServiceRule
                {
                    Id = grant.Get<string>(0),
                    Uid = grant.Get(nameof(GrantAttribute.Uid), 0),
                    Devices = grant.GetArray<string>(nameof(GrantAttribute.Devices)),
                    KernelRights = [.. grant.GetArray<int>(nameof(GrantAttribute.KernelRights)).Select(static right => (KernelRight)right)],
                    Programs = grant.GetArray<string>(nameof(GrantAttribute.Programs)),
                    Contracts = grant.GetArray<string>(nameof(GrantAttribute.Contracts)),
                    Network = grant.Get(nameof(GrantAttribute.Network), false),
                    ListenPorts = grant.GetArray<int>(nameof(GrantAttribute.ListenPorts)),
                    Secrets = grant.Get(nameof(GrantAttribute.Secrets), false),
                    CreateScopes = grant.GetArray<string>(nameof(GrantAttribute.CreateScopes)),
                    Limits = new ResourceLimits
                    {
                        MemoryMiB = GetLimit(grant, nameof(GrantAttribute.MemoryMiB)),
                        Processes = GetLimit(grant, nameof(GrantAttribute.Processes)),
                        CpuPercent = GetLimit(grant, nameof(GrantAttribute.CpuPercent)),
                        OpenFiles = GetLimit(grant, nameof(GrantAttribute.OpenFiles)),
                    },
                }),
            ],
            Settings = [.. file.GetAttributes(attributes, $"{Namespace}{nameof(SettingAttribute)}").Select(static setting => new ImageSetting(setting.Get<string>(0), setting.Get<string>(1), setting.Get<string>(2)))],
            Trust = new ImageTrust
            {
                Owners = [.. file.GetAttributes(attributes, $"{Namespace}{nameof(TrustedOwnerAttribute)}").Select(static owner => new TrustedOwner(owner.Get<string>(0), (PermissionLevel)owner.Get<int>(1)))],
                Certificates = [.. file.GetAttributes(attributes, $"{Namespace}{nameof(PackageCertificateAttribute)}").Select(static certificate => certificate.Get<string>(0))],
                ImageKeys = [.. file.GetAttributes(attributes, $"{Namespace}{nameof(ImageKeyAttribute)}").Select(static key => key.Get<string>(0))],
            },
        };
    }

    // Without a value it is the default of the machine. A 0 that somebody wrote is a mistake, which the check of the grant finds.
    private static int? GetLimit(CustomAttributeValue<string> grant, string name) => grant.NamedArguments.Any(argument => argument.Name == name) ? grant.Get(name, 0) : null;
}
