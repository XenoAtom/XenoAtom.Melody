// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The folders of a machine, which stay when System ends, and the files that the PC has sent.</summary>
internal sealed class DeploymentFolders : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-deploy-").FullName.Replace('\\', '/');

    internal string Run => $"{_root}/run";

    internal string Services => $"{_root}/run/dev";

    internal string Melody => $"{_root}/melody";

    internal string ImageFrameworks => $"{_root}/image/shared";

    internal string Record => $"{Run}/{DeploymentRecord.FileName}";

    /// <summary>Gets the files that the PC has sent, by their hash.</summary>
    internal Dictionary<string, byte[]> Stored { get; } = [];

    /// <summary>Opens the files of the deployments.</summary>
    /// <param name="freeSpace">What the disk has left, or <see langword="null"/> for the one of this computer.</param>
    internal DeploymentStorage CreateStorage(long? freeSpace = null) => new(Services, $"{Melody}/shared", ImageFrameworks, OpenGenerations(), freeSpace is { } space ? () => space : null);

    /// <summary>Opens the generations as PID 1 does it.</summary>
    internal GenerationStore OpenGenerations()
    {
        var generations = new GenerationStore($"{Melody}/bin") { SharedFrameworksRoot = $"{Melody}/shared" };
        generations.UseImage($"{_root}/image/bin");
        return generations;
    }

    /// <summary>Adds the generation of the image, with its framework.</summary>
    internal void AddImageGeneration(string id, string version) => Unpack(CreateGeneration(id, version), $"{_root}/image");

    /// <summary>Writes a request into a folder, without any mark.</summary>
    internal void Unpack(DeploymentRequest request, string folder)
    {
        foreach (DeployedFile file in request.Files)
        {
            string path = $"{folder}/{file.Path}";
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Stored[file.Sha256]);
        }
    }

    internal DeployedFile Store(string path, string text)
    {
        byte[] content = Encoding.UTF8.GetBytes(text);
        string hash = Convert.ToHexStringLower(SHA256.HashData(content));
        Stored[hash] = content;
        return new DeployedFile(path, hash, content.Length);
    }

    /// <summary>Describes a generation, and stores its files.</summary>
    internal DeploymentRequest CreateGeneration(string id, string version, string code = "code", Action<MelodyGenerationManifest>? change = null, string? plan = null)
    {
        DeployedFile system = Store("XenoAtom.Melody.System.dll", $"{code} {id}"), service = Store("services/a/a.dll", "service"), framework = Store("XenoAtom.Melody.dll", $"framework {version}");
        var manifest = new MelodyGenerationManifest
        {
            GenerationId = id,
            EntryAssembly = system.Path,
            FrameworkName = MelodySharedFrameworkInfo.DefaultFrameworkName,
            FrameworkVersion = version,
            Architecture = SystemImageInfo.CurrentArchitecture,
            Files = new() { [system.Path] = system.Sha256, [service.Path] = service.Sha256 },
            FrameworkAssemblies = new() { [framework.Path] = framework.Sha256 },
        };
        DeployedFile[] others = [];
        if (plan is not null)
        {
            others = [Store(BootPlan.FileName, plan)];
            manifest.Files[BootPlan.FileName] = others[0].Sha256;
        }
        change?.Invoke(manifest);
        DeployedFile description = Store(MelodySharedFrameworkInfo.GenerationManifestFileName, JsonSerializer.Serialize(manifest, MelodyGenerationManifestJsonContext.Default.MelodyGenerationManifest));
        return new DeploymentRequest(DeploymentKind.Generation, id,
        [
            .. others.Concat([system, service, description]).Select(file => file with { Path = $"bin/gen-{id}/{file.Path}" }),
            framework with { Path = $"shared/XenoAtom.Melody.App/{version}/{framework.Path}" },
        ], "the test");
    }

    public void Dispose()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 100)
            {
                // A System that has ended in the middle of a deployment can still delete its folder.
                Thread.Sleep(10);
            }
        }
    }
}
