// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>A folder that looks like the sources of Melody, with a small program in place of the builder.</summary>
internal sealed class FakeSources : IDisposable
{
    internal FakeSources(string program)
    {
        Directory.CreateDirectory(Path.Combine(Builder, "Properties"));
        File.WriteAllText(Path.Combine(Root, "substrate.lock.json"), "{}");
        File.WriteAllText(Path.Combine(Builder, "Properties", "launchSettings.json"), """{ "profiles": { "Dev": { "commandName": "Project", "commandLineArgs": "dev", "environmentVariables": { "PROFILE": "used" } } } }""");
        File.WriteAllText(Path.Combine(Builder, "XenoAtom.Melody.Builder.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>Exe</OutputType>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
            </Project>
            """);
        WriteProgram(program);
    }

    internal string Root { get; } = Directory.CreateTempSubdirectory("melody-build-").FullName;

    /// <summary>Gets the folder of the project.</summary>
    internal string Builder => Path.Combine(Root, "src", "XenoAtom.Melody.Builder");

    internal void WriteProgram(string program) => File.WriteAllText(Path.Combine(Builder, "Program.cs"), program);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
