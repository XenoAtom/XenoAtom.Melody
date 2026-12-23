// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Opens a file that the PC has sent. It is called on the loop.</summary>
/// <param name="sha256">The hash of the file, as in <see cref="DeployedFile.Sha256"/>.</param>
/// <param name="cancellationToken">Cancels the call.</param>
internal delegate Task<Stream> OpenDeployedFile(string sha256, CancellationToken cancellationToken);

/// <summary>Where the files of a deployment are. It only needs a file system, so it has no Linux call.</summary>
/// <param name="servicesFolder">The folder in memory for services, <c>/run/melody/dev</c>. It is a file system of its own, without <c>noexec</c>, and somebody else mounts it.</param>
/// <param name="sharedFolder">The folder for the frameworks of added generations, <c>/melody/shared</c>.</param>
/// <param name="imageFrameworks">The folder with the frameworks of the image, <c>/mnt/os/usr/dotnet/shared</c>. In <c>/usr/dotnet/shared</c>, PID 1 also shows the added ones.</param>
/// <param name="generations">The generations of the machine, <c>/melody/bin</c>, with the one of the image.</param>
/// <param name="getFreeSpace">Gets how many bytes the disk with the generations has left, or <see langword="null"/> to ask it.</param>
/// <remarks>
/// <para>A service is in <c>&lt;service&gt;/&lt;number&gt;/</c>. So its next version never writes into the folder from which it runs.</para>
/// <para>
/// A deployed generation is a folder <c>gen-&lt;id&gt;</c> with the file <c>.deployed</c>, and so is its framework. The machine only deletes what has this file: not the generation of an image, and
/// not one that the machine has built itself. The file comes into the folder before the folder gets its final name.
/// </para>
/// <para>What is written or deleted has the name <c>.deploy-…</c> meanwhile, beside the final place and not below it. PID 1 looks at no such folder.</para>
/// <para>Nothing of it runs on the loop, except the opening of the sources.</para>
/// </remarks>
internal sealed class DeploymentStorage(string servicesFolder, string sharedFolder, string imageFrameworks, GenerationStore generations, Func<long>? getFreeSpace = null)
{
    /// <summary>The folder in memory for services on a machine.</summary>
    internal const string ServicesFolder = "/run/melody/dev";

    /// <summary>The beginning of the name of a folder that is not complete.</summary>
    internal const string StagingPrefix = ".deploy-";

    /// <summary>The mode of a file that everybody can execute.</summary>
    internal const UnixFileMode ProgramMode = FolderMode;

    /// <summary>What a new generation leaves free on the disk: the log, the boot record and the states of the services need it.</summary>
    internal const long MinFreeSpace = 32 * MiB;

    private const long MiB = 1024 * 1024;
    private const int BufferSize = 128 * 1024;
    private const UnixFileMode FolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
    private const UnixFileMode FileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly string _frameworks = Path.Combine(sharedFolder, MelodySharedFrameworkInfo.DefaultFrameworkName);

    /// <summary>Gets the generation to go back to while the one that runs is a deployed one on trial, otherwise <see langword="null"/>.</summary>
    /// <param name="running">The generation that runs.</param>
    internal string? FindGenerationBeforeTrial(string running) => generations.FindGenerationBeforeTrial(running);

    /// <summary>Gets whether PID 1 starts a generation at the next start of the machine.</summary>
    /// <param name="id">The id of the generation.</param>
    internal bool IsConfirmed(string id) => generations.LoadBootRecord(out _).ConfirmedGenerationId == id;

    /// <summary>Gets the folder of a deployed service.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="deployment">The number of the deployment.</param>
    internal string GetServiceFolder(string service, int deployment) => $"{servicesFolder}/{service}/{deployment}";

    /// <summary>Gets how many bytes of the memory some folders of services take.</summary>
    /// <param name="folders">The folders. Others than those of this object count nothing.</param>
    internal long GetServicesSize(IEnumerable<string> folders) =>
        folders.Where(IsServiceFolder).Sum(static folder => new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(static file => (file.Length + 4095) / 4096 * 4096));

    /// <summary>Copies the files of a service.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="deployment">The number of the deployment.</param>
    /// <param name="files">The files, which <see cref="DeploymentCheck"/> has checked.</param>
    /// <param name="open">Opens the files.</param>
    /// <returns>The folder.</returns>
    /// <exception cref="InvalidDataException">A copy is not what the request says.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    internal async Task<string> WriteServiceAsync(string service, int deployment, DeployedFile[] files, OpenDeployedFile open)
    {
        string folder = GetServiceFolder(service, deployment);
        await WriteAsync(folder, files, open);
        return folder;
    }

    /// <summary>Deletes all folders of services that nobody uses, also those of a System that has ended. What cannot be deleted only takes memory.</summary>
    /// <param name="used">The folders that are used.</param>
    internal Task CleanServicesAsync(IEnumerable<string> used)
    {
        string[] kept = [.. used];
        return Task.Run(() =>
        {
            if (!Directory.Exists(servicesFolder)) return;
            foreach (string service in Directory.GetDirectories(servicesFolder))
            {
                foreach (string folder in Directory.GetDirectories(service))
                {
                    if (!kept.Contains($"{servicesFolder}/{Path.GetFileName(service)}/{Path.GetFileName(folder)}")) TryDelete(folder);
                }
                if (!Directory.EnumerateFileSystemEntries(service).Any()) TryDelete(service);
            }
        });
    }

    /// <summary>
    /// Installs a generation, so that PID 1 can start it. Before that, it deletes the earlier deployed ones, except those that run, that a boot record names, or that are the same. The generation of
    /// the image is already there. When it fails, nothing of the new one stays on the disk.
    /// </summary>
    /// <param name="id">The id of the generation.</param>
    /// <param name="running">The generation that runs.</param>
    /// <param name="files">The files, which <see cref="DeploymentCheck"/> has checked.</param>
    /// <param name="open">Opens the files.</param>
    /// <exception cref="InvalidDataException">A copy is not what the request says, or the generation is not valid.</exception>
    /// <exception cref="IOException">The disk has too little space, or a file cannot be written.</exception>
    internal async Task InstallGenerationAsync(string id, string running, DeployedFile[] files, OpenDeployedFile open)
    {
        if (id == generations.ImageGenerationId) return;
        string version = DeploymentCheck.GetFrameworkVersion(files);
        await Task.Run(() => CleanGenerations([id, running], version));
        try
        {
            await InstallAsync(id, running, version, files, open);
        }
        catch
        {
            await Task.Run(() => CleanGenerations([running], string.Empty));
            throw;
        }
    }

    private async Task InstallAsync(string id, string running, string version, DeployedFile[] files, OpenDeployedFile open)
    {
        string binPrefix = $"bin/{GenerationStore.GenerationPrefix}{id}/";
        string sharedPrefix = $"shared/{MelodySharedFrameworkInfo.DefaultFrameworkName}/{version}/";
        string stagedGeneration = Path.Combine(generations.RootDirectory, StagingPrefix + id);
        string stagedFramework = Path.Combine(sharedFolder, StagingPrefix + version);

        // First the generation, because its manifest tells what the framework has to be.
        await StageAsync(stagedGeneration, Select(files, binPrefix), open);
        MelodyGenerationManifest manifest = await Task.Run(() =>
        {
            CheckIsForDevelopment(stagedGeneration, id);
            return ReadManifest(stagedGeneration, id, version, Select(files, binPrefix));
        });

        // A version of the image is the one that runs, whatever else has the same name.
        bool isInImage = Directory.Exists(Path.Combine(imageFrameworks, MelodySharedFrameworkInfo.DefaultFrameworkName, version));
        string frameworks = isInImage ? imageFrameworks : sharedFolder;
        string framework = Path.Combine(_frameworks, version);
        if (!isInImage && !await Task.Run(() => HasFramework(framework, manifest)))
        {
            await StageAsync(stagedFramework, Select(files, sharedPrefix), open);
            await Task.Run(() => Install(stagedFramework, framework));
        }

        await Task.Run(() =>
        {
            File.WriteAllText(Path.Combine(stagedGeneration, GenerationStore.DeployedFileName), string.Empty);
            RemoveOtherGeneration(id, running, stagedGeneration);

            // It compares all hashes of the manifest, also those of the framework, before the generation gets its name.
            new GenerationStore(generations.RootDirectory) { SharedFrameworksRoot = frameworks }.StageAndInstallGeneration(id, stagedGeneration, [manifest.EntryAssembly, MelodySharedFrameworkInfo.GenerationManifestFileName]);
        });
    }

    /// <summary>The store keeps a valid generation with the same id, because the id should tell the content. When it does not, the old one would run without a word.</summary>
    private void RemoveOtherGeneration(string id, string running, string staged)
    {
        string existing = generations.GetGenerationDirectory(id);
        string manifest = Path.Combine(existing, MelodySharedFrameworkInfo.GenerationManifestFileName);
        if (!Directory.Exists(existing)) return;
        if (File.Exists(manifest) && File.ReadAllBytes(manifest).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(staged, MelodySharedFrameworkInfo.GenerationManifestFileName)))) return;
        if (id == running || !IsDeployed(existing) || generations.FindRecordedGenerations()?.Contains(id) != false)
            throw new InvalidDataException($"The machine has another generation with the id '{id}', which it still needs. Build the new one with an id of its own.");
        Delete(existing);
    }

    private bool IsServiceFolder(string folder) => folder.StartsWith(servicesFolder + "/", StringComparison.Ordinal) && Directory.Exists(folder);

    private static DeployedFile[] Select(DeployedFile[] files, string prefix) =>
        [.. files.Where(file => file.Path.StartsWith(prefix, StringComparison.Ordinal)).Select(file => file with { Path = file.Path[prefix.Length..] })];

    /// <summary>Refuses the generation of an image without deployments: nobody there would ask the PC, so it would stay, and the PC would never reach the machine again.</summary>
    /// <remarks>It reads nothing else of the boot plan, whose format can be one that only the new System knows. A generation without a boot plan runs the services of the image.</remarks>
    private static void CheckIsForDevelopment(string folder, string id)
    {
        string path = Path.Combine(folder, BootPlan.FileName);
        if (!File.Exists(path) || IsForDevelopment(File.ReadAllBytes(path))) return;
        throw new InvalidDataException($"The generation '{id}' is not for development, so no PC could reach the machine any more. Build it from an image project with [assembly: DevelopmentImage].");

        static bool IsForDevelopment(byte[] plan)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(plan);
                return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("development", out JsonElement value) && value.ValueKind == JsonValueKind.True;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>Reads the manifest of a generation, and checks that it knows each file. Nobody would ever notice a changed file that it does not know.</summary>
    private static MelodyGenerationManifest ReadManifest(string folder, string id, string version, DeployedFile[] files)
    {
        const string name = MelodySharedFrameworkInfo.GenerationManifestFileName;
        MelodyGenerationManifest manifest = MelodyGenerationManifest.Parse(File.ReadAllText(Path.Combine(folder, name)));
        if (manifest.GenerationId != id) throw new InvalidDataException($"The {name} is the one of the generation '{manifest.GenerationId}', and the request is for '{id}'.");
        if (manifest.FrameworkName != MelodySharedFrameworkInfo.DefaultFrameworkName || manifest.FrameworkVersion != version)
            throw new InvalidDataException($"The generation needs {manifest.FrameworkName} {manifest.FrameworkVersion}, and the request brings {MelodySharedFrameworkInfo.DefaultFrameworkName} {version}. Build both together.");
        if (Array.Find(files, file => file.Path != name && !manifest.Files.ContainsKey(file.Path)) is { } unknown) throw new InvalidDataException($"The {name} does not have the file '{unknown.Path}'. Build the generation again.");
        return manifest;
    }

    /// <summary>Gets whether a framework is already there. A different one with the same version is deleted when it was deployed, because no generation that stays can use it.</summary>
    private bool HasFramework(string framework, MelodyGenerationManifest manifest)
    {
        if (!Directory.Exists(framework)) return false;
        string? wrong = manifest.FrameworkAssemblies.FirstOrDefault(assembly => !HasContent(Path.Combine(framework, assembly.Key), assembly.Value)).Key;
        if (wrong is null) return true;
        if (!IsDeployed(framework) || FindGenerations().Any(generation => ReadFrameworkVersion(generation) == manifest.FrameworkVersion))
            throw new InvalidDataException($"The machine has another framework with the version {manifest.FrameworkVersion}, whose {wrong} differs, and a generation uses it. Build the generation again, so that its framework gets a version of its own.");
        Delete(framework);
        return false;

        static bool HasContent(string path, string sha256)
        {
            if (!File.Exists(path)) return false;
            using FileStream file = File.OpenRead(path);
            return Convert.ToHexStringLower(SHA256.HashData(file)) == sha256;
        }
    }

    /// <summary>Gives a complete framework its name.</summary>
    private void Install(string staged, string final)
    {
        File.WriteAllText(Path.Combine(staged, GenerationStore.DeployedFileName), string.Empty);
        GenerationStore.FlushDirectoryTree(staged);
        CreateFolder(_frameworks);
        Directory.Move(staged, final);
        foreach (string changed in (string[])[_frameworks, sharedFolder])
        {
            using var directory = new SecureDirectory(changed);
            directory.Flush();
        }
    }

    /// <summary>Deletes what is not complete, and the deployed generations and frameworks that nobody needs.</summary>
    /// <param name="kept">Generations that stay, besides those of the boot records.</param>
    /// <param name="version">A framework that stays, besides those of the generations. It can be empty.</param>
    private void CleanGenerations(string[] kept, string version)
    {
        foreach (string parent in (string[])[generations.RootDirectory, sharedFolder])
        {
            foreach (string rest in Directory.Exists(parent) ? Directory.GetDirectories(parent, StagingPrefix + "*") : []) TryDelete(rest);
        }

        // Without the records nobody knows to which generation PID 1 can go back.
        if (generations.FindRecordedGenerations() is not { } recorded)
        {
            Log.Warn("A boot record cannot be read, so no earlier generation is deleted.");
            return;
        }
        foreach (string generation in FindGenerations())
        {
            string id = Path.GetFileName(generation)[GenerationStore.GenerationPrefix.Length..];
            if (IsDeployed(generation) && !recorded.Contains(id) && !kept.Contains(id)) TryDelete(generation);
        }

        string?[] versions = [version, .. FindGenerations().Select(ReadFrameworkVersion)];
        if (versions.Contains(null)) return;
        foreach (string framework in Directory.Exists(_frameworks) ? Directory.GetDirectories(_frameworks) : [])
        {
            if (IsDeployed(framework) && !versions.Contains(Path.GetFileName(framework))) TryDelete(framework);
        }
    }

    private string[] FindGenerations() => Directory.Exists(generations.RootDirectory) ? Directory.GetDirectories(generations.RootDirectory, GenerationStore.GenerationPrefix + "*") : [];

    private static bool IsDeployed(string folder) => File.Exists(Path.Combine(folder, GenerationStore.DeployedFileName));

    /// <summary>Gets the framework of a generation: an empty text when it uses none of its own, or <see langword="null"/> when nobody knows.</summary>
    private static string? ReadFrameworkVersion(string generation)
    {
        try
        {
            string path = Path.Combine(generation, MelodySharedFrameworkInfo.GenerationManifestFileName);
            return File.Exists(path) ? MelodyGenerationManifest.Parse(File.ReadAllText(path)).FrameworkVersion : string.Empty;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Warn($"No framework is deleted, because the manifest of {generation} cannot be read: {exception.Message}");
            return null;
        }
    }

    /// <summary>Copies files to the disk, if it has the space for them.</summary>
    private async Task StageAsync(string folder, DeployedFile[] files, OpenDeployedFile open)
    {
        long free = await Task.Run(() =>
        {
            string parent = Path.GetDirectoryName(folder)!;
            CreateFolder(parent);
            return getFreeSpace?.Invoke() ?? new DriveInfo(parent).AvailableFreeSpace;
        });
        long needed = files.Sum(static file => file.Length);
        if (free < needed + MinFreeSpace)
            throw new IOException($"The disk of the machine has {free / MiB} MiB left. The generation needs {(needed + MiB - 1) / MiB} MiB, and {MinFreeSpace / MiB} MiB have to stay free for the log and the state of the machine. Make space on the disk, or use a larger one.");
        await WriteAsync(folder, files, open);
    }

    /// <summary>Copies files into a new folder. What is there already is deleted.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="files">The files, whose paths are checked.</param>
    /// <param name="open">Opens the files.</param>
    /// <param name="mode">Who can do what with the files.</param>
    /// <param name="cancellationToken">Stops opening and copying files. Deployments use no token because they outlive their caller.</param>
    /// <exception cref="InvalidDataException">A copy is not what the caller says.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    internal static async Task WriteAsync(string folder, DeployedFile[] files, OpenDeployedFile open, UnixFileMode mode = FileMode, CancellationToken cancellationToken = default)
    {
        await Task.Run(() =>
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            CreateFolder(folder);
        });
        await AddAsync(folder, files, open, mode, cancellationToken);
    }

    /// <summary>Copies files into a folder. One that is already there is replaced.</summary>
    /// <param name="folder">The folder. It has no links.</param>
    /// <param name="files">The files, whose paths are checked.</param>
    /// <param name="open">Opens the files.</param>
    /// <param name="mode">Who can do what with the files.</param>
    /// <param name="cancellationToken">Stops opening and copying files. Deployments use no token because they outlive their caller.</param>
    /// <exception cref="InvalidDataException">A copy is not what the caller says.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    internal static async Task AddAsync(string folder, DeployedFile[] files, OpenDeployedFile open, UnixFileMode mode = FileMode, CancellationToken cancellationToken = default)
    {
        await Task.Run(() =>
        {
            foreach (string parent in files.Select(static file => Path.GetDirectoryName(file.Path)!).Where(static parent => parent.Length > 0).Distinct()) CreateFolder(folder, parent);
        }, cancellationToken);
        foreach (DeployedFile file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Stream source;
            try
            {
                source = await open(file.Sha256, cancellationToken);
            }
            catch (JsonRpcException exception)
            {
                throw new InvalidDataException($"The file '{file.Path}' cannot be opened. Send it to the machine again. {exception.Message}", exception);
            }
            await Task.Run(() =>
            {
                // Always run the disposal, even when cancellation arrives before this work starts.
                using (source) Copy(source, Path.Combine(folder, file.Path), file, mode, cancellationToken);
            });
        }
    }

    /// <summary>Copies a file. The hash is that of the bytes that are written, because somebody else can still change the source.</summary>
    private static void Copy(Stream source, string path, DeployedFile file, UnixFileMode mode, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var target = new FileStream(path, System.IO.FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 0))
        {
            var buffer = new byte[Math.Clamp(file.Length + 1, 1, BufferSize)];
            long length = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = source.Read(buffer);
                if (count == 0) break;
                length += count;

                // Not one byte more, because the limit for all files counts what the request says.
                if (length > file.Length) break;
                hash.AppendData(buffer, 0, count);
                target.Write(buffer, 0, count);
            }
            if (length != file.Length) throw new InvalidDataException($"The file '{file.Path}' has {(length > file.Length ? "more" : "fewer")} than the {file.Length} bytes that the request says. Send it to the machine again.");
        }
        string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (actual != file.Sha256) throw new InvalidDataException($"The file '{file.Path}' has the SHA-256 {actual}, and the request says {file.Sha256}. Send it to the machine again.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, mode);
    }

    private static void CreateFolder(string root, string path)
    {
        string folder = root;
        foreach (string name in path.Split('/', '\\')) CreateFolder(folder = Path.Combine(folder, name));
    }

    /// <summary>Each service has a user of its own, so each one has to be able to read the folder, whatever mask System has.</summary>
    private static void CreateFolder(string folder)
    {
        if (Directory.Exists(folder)) return;
        string parent = Path.GetDirectoryName(folder)!;
        if (!Directory.Exists(parent)) CreateFolder(parent);
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, FolderMode);
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Delete(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"{folder} cannot be deleted: {exception.Message}");
        }
    }

    /// <summary>First another name, so that nobody can start what is only half there.</summary>
    private static void Delete(string folder)
    {
        string name = Path.GetFileName(folder);
        if (name.StartsWith(GenerationStore.GenerationPrefix, StringComparison.Ordinal))
        {
            string renamed = Path.Combine(Path.GetDirectoryName(folder)!, StagingPrefix + name);
            Directory.Move(folder, renamed);
            folder = renamed;
        }
        Directory.Delete(folder, recursive: true);
    }
}
