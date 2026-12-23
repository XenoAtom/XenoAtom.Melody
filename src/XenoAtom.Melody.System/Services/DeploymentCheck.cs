// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Checks a request to deploy something before anything happens. The paired PC sends it, but a mistake there must not write anywhere else, or fill the memory.</summary>
internal static class DeploymentCheck
{
    /// <summary>The size of the folder in memory with all deployed services. The version that runs stays there until the new one works.</summary>
    internal const long ServicesSize = 256 * MiB;

    /// <summary>The most that a generation can have. A real one has about 100 MiB with its framework.</summary>
    internal const long MaxGenerationSize = 1024 * MiB;

    /// <summary>The most that one change of the sources on the machine can have.</summary>
    internal const long MaxSourcesSize = 16 * MiB;

    /// <summary>The size of the folder in memory with the files of all debuggers that run.</summary>
    internal const long DebuggersSize = 512 * MiB;

    /// <summary>The most that the files of one debugger can have. That of Microsoft has about 150 MiB.</summary>
    internal const long MaxDebuggerSize = DebuggersSize / 2;

    /// <summary>The longest <c>service.json</c>.</summary>
    internal const int MaxManifestLength = 32 * 1024;

    private const long MiB = 1024 * 1024;
    private const int MaxArguments = 64, MaxArgumentLength = 4096;
    private const int MaxPathLength = 512, MaxNameLength = 200, MaxOwnerLength = 200;

    // What a file takes in memory at least.
    private const int PageSize = 4096;

    /// <summary>Finds the first mistake.</summary>
    /// <param name="request">The request. Everything in it can have any value, also <see langword="null"/>.</param>
    /// <param name="used">How many bytes the deployed services have in memory now.</param>
    /// <returns>What is wrong and what helps, or <see langword="null"/>.</returns>
    internal static string? FindProblem(DeploymentRequest request, long used)
    {
        if (string.IsNullOrWhiteSpace(request.Owner) || request.Owner.Length > MaxOwnerLength || request.Owner.Any(char.IsControl))
            return $"The owner has to be a text of at most {MaxOwnerLength} characters without control characters, such as the name of the tool and its folder.";

        switch (request.Kind)
        {
            case DeploymentKind.Service when !ServiceName.IsValid(request.Id):
                return $"'{Show(request.Id)}' is not the id of a service. It needs {ServiceName.Rule}.";
            case DeploymentKind.Generation when !GenerationStore.IsValidGenerationId(request.Id):
                return $"'{Show(request.Id)}' is not the id of a generation. It has at most 64 letters, digits, hyphens and underscores.";
            case not (DeploymentKind.Service or DeploymentKind.Generation):
                return $"This version of Melody cannot deploy '{(int)request.Kind}'. It knows services and generations.";
        }

        if (FindLaunchProblem(request) is { } launch) return launch;
        if (request.Files is not { Length: > 0 } files) return "The request has no files. It needs all files of the new version, also those that the machine has already.";
        if (request.Kind == DeploymentKind.Service)
        {
            return FindFileProblem(files, ServicesSize - used, $"Deployed services can have {ServicesSize / MiB} MiB of memory together, and {(used + MiB - 1) / MiB} MiB of it are used. Remove deployed services that you do not need, or deploy fewer files.")
                ?? FindServiceProblem(files) ?? FindFolderProblem(files);
        }
        return FindFileProblem(files, MaxGenerationSize, $"A generation can have {MaxGenerationSize / MiB} MiB with its framework.") ?? FindGenerationProblem(request.Id, files) ?? FindFolderProblem(files);
    }

    private static string? FindLaunchProblem(DeploymentRequest request)
    {
        if (request.Launch is null) return null;
        if (request.Kind != DeploymentKind.Service) return "Only a service can have settings for its start. Leave them out for a generation.";
        if (request.Launch.HotReload is not { } hotReload) return null;
        return hotReload.FindProblem() ?? (request.Files?.Any(file => file?.Path == hotReload.Agent) == true ? null : $"The agent of Hot Reload, '{Show(hotReload.Agent)}', is not among the files. Add it to them.");
    }

    /// <summary>Finds the first mistake in files for the sources on the machine.</summary>
    /// <param name="files">The files. Everything in them can have any value, also <see langword="null"/>.</param>
    /// <returns>What is wrong and what helps, or <see langword="null"/>.</returns>
    internal static string? FindSourceProblem(DeployedFile[]? files) => files is not { Length: > 0 }
        ? "There are no files to write."
        : FindFileProblem(files, MaxSourcesSize, $"One call can write {MaxSourcesSize / MiB} MiB. Write the rest with another one.") ?? FindFolderProblem(files);

    /// <summary>Finds the first mistake in a request for a debugger.</summary>
    /// <param name="start">The request. Everything in it can have any value, also <see langword="null"/>.</param>
    /// <returns>What is wrong and what helps, or <see langword="null"/>.</returns>
    internal static string? FindDebuggerProblem(DebuggerStart start)
    {
        if (!FileHash.IsValid(start.Files)) return "The list of the files of the debugger needs its SHA-256 as 64 hexadecimal digits in lower case.";
        if (FindPathProblem(start.Program ?? string.Empty) is { } problem) return $"The path '{Show(start.Program)}' of the debugger is not possible: {problem}";
        return start.Arguments is { Length: <= MaxArguments } arguments && Array.TrueForAll(arguments, static argument => argument is { Length: <= MaxArgumentLength } && !argument.Contains('\0'))
            ? null : $"A debugger can have {MaxArguments} arguments, each one with {MaxArgumentLength} characters and without a NUL.";
    }

    /// <summary>Finds the first mistake in the files of a debugger.</summary>
    /// <param name="program">The path of its program.</param>
    /// <param name="files">The files. Everything in them can have any value, also <see langword="null"/>.</param>
    /// <returns>What is wrong and what helps, or <see langword="null"/>.</returns>
    internal static string? FindDebuggerFileProblem(string program, DeployedFile[] files) =>
        FindFileProblem(files, MaxDebuggerSize, $"A debugger can have {MaxDebuggerSize / MiB} MiB.") ?? FindFolderProblem(files)
        ?? (Array.Exists(files, file => file.Path == program) ? null : $"The program '{Show(program)}' is not among the files of the debugger.");

    private static string? FindFileProblem(DeployedFile[] files, long limit, string tooLarge)
    {
        long sum = 0;
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DeployedFile file in files)
        {
            if (file?.Path is null) return "A file has no path.";
            if (FindPathProblem(file.Path) is { } problem) return $"The path '{Show(file.Path)}' is not possible: {problem}";
            if (!FileHash.IsValid(file.Sha256)) return $"The file '{file.Path}' needs its SHA-256 as 64 hexadecimal digits in lower case.";
            if (file.Length < 0) return $"The file '{file.Path}' has the length {file.Length}.";
            if (!paths.TryAdd(file.Path, file.Path))
                return paths[file.Path] == file.Path ? $"The file '{file.Path}' is there twice." : $"The files '{paths[file.Path]}' and '{file.Path}' differ only in upper and lower case. Rename one of them.";

            // Each part before it goes into the sum, so that the sum cannot overflow.
            sum += file.Length > limit ? limit + 1 : (file.Length + PageSize - 1) / PageSize * PageSize;
            if (sum > limit) return "The files are too large. " + tooLarge;
        }
        return null;
    }

    /// <summary>Checks the <c>service.json</c> after it was copied.</summary>
    /// <param name="request">The request, which has no other mistakes.</param>
    /// <param name="manifest">The content of the file.</param>
    /// <returns>What is wrong and what helps, or <see langword="null"/>.</returns>
    internal static string? FindManifestProblem(DeploymentRequest request, ServiceManifest manifest)
    {
        if (manifest.Id != request.Id) return $"The {ServiceManifest.FileName} is the one of {manifest.Id}, and the request is for {request.Id}. Deploy the folder of {request.Id}, or ask for {manifest.Id}.";
        return Array.Exists(request.Files, file => file.Path == manifest.Entry) ? null : $"The {ServiceManifest.FileName} names the program {manifest.Entry}, which is not among the files. Deploy the whole output of the build.";
    }

    /// <summary>Gets the version of the framework that a generation brings.</summary>
    /// <param name="files">The files of a request without mistakes.</param>
    internal static string GetFrameworkVersion(DeployedFile[] files)
    {
        string path = Array.Find(files, static file => file.Path.StartsWith(FrameworkFolder, StringComparison.Ordinal))!.Path;
        return path[FrameworkFolder.Length..path.IndexOf('/', FrameworkFolder.Length)];
    }

    private static string FrameworkFolder => $"shared/{MelodySharedFrameworkInfo.DefaultFrameworkName}/";

    private static string? FindServiceProblem(DeployedFile[] files)
    {
        if (Array.Find(files, static file => file.Path == ServiceManifest.FileName) is not { } manifest) return $"There is no {ServiceManifest.FileName}. The build writes it beside the assembly of the service. Deploy that folder.";
        return manifest.Length > MaxManifestLength ? $"The {ServiceManifest.FileName} has {manifest.Length} bytes. It can have {MaxManifestLength}." : null;
    }

    private static string? FindGenerationProblem(string id, DeployedFile[] files)
    {
        string generation = $"bin/{GenerationStore.GenerationPrefix}{id}/";
        string? version = null;
        foreach (string path in files.Select(static file => file.Path))
        {
            if (path.EndsWith("/" + GenerationStore.DeployedFileName, StringComparison.OrdinalIgnoreCase)) return $"The file '{path}' belongs to System. Leave it out.";
            if (path.StartsWith(generation, StringComparison.Ordinal)) continue;
            string[] names = path.Split('/');
            if (!path.StartsWith(FrameworkFolder, StringComparison.Ordinal) || names.Length < 4)
                return $"The file '{path}' cannot be a part of the generation. It can only have files below '{generation}' and '{FrameworkFolder}<version>/'.";
            if (version is not null && names[2] != version) return $"The generation brings the versions {version} and {names[2]} of the framework. It can only have one.";
            version = names[2];
        }
        if (version is null) return $"The generation has no files below '{FrameworkFolder}<version>/'. The command 'generation' of the builder writes both folders.";

        // PID 1 leaves out a folder with this name.
        if (!char.IsAsciiDigit(version[0]) || !version.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') || version.Contains(".tmp.", StringComparison.Ordinal)) return $"'{version}' cannot be the version of a framework.";
        string manifest = generation + MelodySharedFrameworkInfo.GenerationManifestFileName;
        return Array.Exists(files, file => file.Path == manifest) ? null : $"There is no '{manifest}'. The command 'generation' of the builder writes it.";
    }

    private static string? FindFolderProblem(DeployedFile[] files)
    {
        Dictionary<string, string> paths = files.ToDictionary(static file => file.Path, static file => file.Path, StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths.Values)
        {
            for (int end = path.LastIndexOf('/'); end > 0; end = path.LastIndexOf('/', end - 1))
            {
                if (paths.TryGetValue(path[..end], out string? file)) return $"'{file}' is a file, and also the folder of '{path}'.";
            }
        }
        return null;
    }

    private static string? FindPathProblem(string path)
    {
        if (path.Length > MaxPathLength) return $"it has more than {MaxPathLength} characters.";
        if (path.StartsWith('/')) return "it has to be relative.";
        if (!ServiceEntry.IsValidPath(path)) return "it has to be names with '/' between them, without '.', '..', '\\' and control characters.";
        return Array.Exists(path.Split('/'), static name => Encoding.UTF8.GetByteCount(name) > MaxNameLength) ? $"a name in it has more than {MaxNameLength} bytes." : null;
    }

    /// <summary>The text can be anything, and goes into an error for a terminal.</summary>
    private static string Show(string? text) => string.Concat((text ?? string.Empty).Take(100).Select(static c => char.IsControl(c) ? '?' : c));
}
