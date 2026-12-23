// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>A Melody package as <c>dotnet pack</c> writes it, whose parts a test can change.</summary>
internal sealed record TestPackage
{
    public const string RuntimeConfig = """{ "runtimeOptions": { "tfm": "net11.0", "rollForward": "LatestMajor", "framework": { "name": "XenoAtom.Melody.App", "version": "0.0.0-0" } } }""";

    public string Id { get; init; } = "sample.clock";

    public string Version { get; init; } = "1.2.0";

    public string? NuspecId { get; init; }

    public string? NuspecVersion { get; init; }

    public string PackageTypes { get; init; } = """<packageTypes><packageType name="MelodyService" /></packageTypes>""";

    public string Dependencies { get; init; } = string.Empty;

    /// <summary>Gets the manifest, or <see langword="null"/> for a simple one with <see cref="Id"/> and <see cref="Version"/>.</summary>
    public string? ServiceJson { get; init; }

    public Func<ServiceManifest, ServiceManifest> ChangeManifest { get; init; } = static manifest => manifest;

    public Dictionary<string, string> AppFiles { get; init; } = new(StringComparer.Ordinal)
    {
        ["Clock.Service.dll"] = "MZ the program",
        ["Clock.Service.deps.json"] = "{}",
        ["Clock.Service.runtimeconfig.json"] = RuntimeConfig,
        ["runtimes/linux-x64/native/libclock.so"] = "ELF a library",
    };

    public List<TestZipEntry> Others { get; init; } = [];

    public ServiceManifest Manifest => ChangeManifest(new ServiceManifest { Id = Id, Version = Version, Entry = "Clock.Service.dll", Start = ServiceStart.Boot });

    public TestZip ToZip()
    {
        string nuspec = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
              <metadata>
                <id>{NuspecId ?? ToPackageId(Id)}</id>
                <version>{NuspecVersion ?? Version}</version>
                <authors>Test</authors>
                <description>A service of the tests.</description>
                {PackageTypes}
                {Dependencies}
              </metadata>
            </package>
            """;
        var zip = new TestZip()
            .Add("_rels/.rels", "<Relationships />")
            .Add($"{ToPackageId(Id)}.nuspec", nuspec)
            .Add("melody/service.json", ServiceJson ?? Manifest.ToJson());
        foreach ((string path, string content) in AppFiles) zip.Add($"melody/app/{path}", content);
        foreach (TestZipEntry other in Others) zip.Add(other);
        zip.Add("[Content_Types].xml", "<Types />");
        return zip;
    }

    public byte[] Build() => ToZip().Build();

    public static string ToPackageId(string id) => string.Join('.', id.Split('.').Select(static part => char.ToUpperInvariant(part[0]) + part[1..]));

    public static string Hash(byte[] file) => Convert.ToHexStringLower(SHA256.HashData(file));
}
