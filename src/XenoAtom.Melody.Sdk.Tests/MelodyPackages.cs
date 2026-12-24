// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>The packages of the solution in a folder, for projects outside of the repository. Nothing of it gets into the package folder of the user: the next build can have the same version.</summary>
internal sealed partial class MelodyPackages
{
    private MelodyPackages(string folder) => Folder = folder;

    /// <summary>Gets the folder. A project below it uses the packages.</summary>
    public string Folder { get; }

    /// <summary>Gets the files of the packages.</summary>
    public string[] Files => Directory.GetFiles(Path.Combine(Folder, "feed"), "*.nupkg");

    /// <summary>Gets the version of the SDK.</summary>
    public string Version => Path.GetFileNameWithoutExtension(Files.Single(static file => Path.GetFileName(file).StartsWith("XenoAtom.Melody.Sdk.", StringComparison.Ordinal)))["XenoAtom.Melody.Sdk.".Length..];

    /// <summary>Packs everything that a release publishes. The projects are built already. It waits for other tests that pack the same solution, also those of another project.</summary>
    /// <param name="folder">An empty folder outside of the repository.</param>
    /// <param name="solution">The solution.</param>
    /// <param name="configuration">The configuration that was built.</param>
    /// <param name="cancellationToken">Ends the command.</param>
    public static async Task<MelodyPackages> PackAsync(string folder, string solution, string configuration, CancellationToken cancellationToken)
    {
        string user = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } packages ? packages : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        // The packages of others come from the folder of the user, where the build of this repository has put them.
        await File.WriteAllTextAsync(Path.Combine(folder, "nuget.config"), $"""
            <configuration>
              <config><add key="globalPackagesFolder" value="packages" /></config>
              <fallbackPackageFolders><clear /><add key="user" value="{user}" /></fallbackPackageFolders>
              <packageSources><clear /><add key="melody" value="feed" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
              <packageSourceMapping>
                <clear />
                <packageSource key="melody"><package pattern="XenoAtom.Melody" /><package pattern="XenoAtom.Melody.*" /></packageSource>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """, cancellationToken);

        // The command writes into the projects, and two at the same time disturb each other.
        using FileStream turn = await WaitForTurnAsync(solution, cancellationToken);

        // A version of its own: two branches can have the same one, and the folder of the user the packages of the other branch.
        string version = $"-property:MinVerVersionOverride=0.0.0-test.{Guid.NewGuid():N}";
        await RunDotnetAsync(folder, ["pack", solution, "--configuration", configuration, "--no-build", "--output", Path.Combine(folder, "feed"), version, "-nologo", "-nodeReuse:false"], cancellationToken);
        return new MelodyPackages(folder);
    }

    private static async Task<FileStream> WaitForTurnAsync(string solution, CancellationToken cancellationToken)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(solution)!, "..", "out")).FullName, "pack.lock");
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    /// <summary>Writes a service that no image knows: <c>sample.hello</c>. It asks <c>melody.network</c> whether the machine has a network.</summary>
    /// <returns>The path of the project.</returns>
    public async Task<string> CreateServiceAsync()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Folder, "Hello")).FullName, project = Path.Combine(folder, "Hello.csproj");
        await File.WriteAllTextAsync(project, $"""
            <Project Sdk="XenoAtom.Melody.Sdk/{Version}">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>MelodyService</OutputType>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="XenoAtom.Melody.Contracts" Version="$(MelodyPackageVersion)" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(folder, "Program.cs"), """
            using System.Text.Json.Serialization;
            using XenoAtom.Melody.Contracts;

            return await MelodyHost.RunAsync<HelloService>(args);

            [MelodyContract("sample.hello", 1, Json = typeof(HelloJson))]
            public interface IHello
            {
                [Idempotent]
                Task<string> GreetAsync(string name, CancellationToken cancellationToken = default);
            }

            [JsonSerializable(typeof(string))]
            public sealed partial class HelloJson : JsonSerializerContext;

            [MelodyService("sample.hello", Start = ServiceStart.Boot)]
            internal sealed class HelloService(ServiceContext context, INetwork network) : IHello, IServiceStart
            {
                public Task StartAsync(CancellationToken cancellationToken)
                {
                    context.Log.Info("Hello from outside of the repository.");
                    return Task.CompletedTask;
                }

                public async Task<string> GreetAsync(string name, CancellationToken cancellationToken) =>
                    $"Hello {name}, the machine is {((await network.GetStateAsync(cancellationToken)).IsOnline ? "online" : "offline")}.";
            }
            """);
        return project;
    }

    /// <summary>Writes an app that no image knows: <c>sample.blue</c>. It fills the screen until somebody presses Escape.</summary>
    /// <returns>The path of the project.</returns>
    public async Task<string> CreateAppAsync()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Folder, "Blue")).FullName, project = Path.Combine(folder, "Blue.csproj");
        await File.WriteAllTextAsync(project, $"""
            <Project Sdk="XenoAtom.Melody.Sdk/{Version}">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <OutputType>MelodyApp</OutputType>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="XenoAtom.Melody.Surfaces" Version="$(MelodyPackageVersion)" />
              </ItemGroup>
            </Project>
            """);
        await File.WriteAllTextAsync(Path.Combine(folder, "Program.cs"), """
            using XenoAtom.Melody.Contracts;
            using XenoAtom.Melody.Surfaces;

            [assembly: MelodyApp("sample.blue")]

            await using MelodyClient melody = await MelodyClient.ConnectAsync();
            await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Blue"));
            using var swapchain = new PixelSwapchain(surface);

            bool isOpen = true;
            while (isOpen)
            {
                if (await swapchain.BeginAsync() is { } frame)
                {
                    frame.Pixels.Fill(0x336699);
                    swapchain.Present();
                }
                while (surface.TryReadEvent(out SurfaceEvent? e)) isOpen &= e is not ({ CloseRequested: true } or { Key: { IsDown: true, Key: KeyNames.Escape } });
            }
            Console.WriteLine("No more blue.");
            """);
        return project;
    }

    /// <summary>Runs a command of <c>dotnet</c>.</summary>
    /// <param name="folder">The folder in which it runs.</param>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">Ends the command.</param>
    /// <returns>What it has written.</returns>
    public static async Task<string> RunDotnetAsync(string folder, string[] arguments, CancellationToken cancellationToken)
    {
        using Process process = CreateDotnet(folder, arguments);
        return await RunAsync(process, expectedExitCode: 0, cancellationToken);
    }

    /// <summary>Runs a process of <see cref="CreateDotnet"/>.</summary>
    /// <param name="process">The process, which nobody has started yet.</param>
    /// <param name="expectedExitCode">The exit code that it must have.</param>
    /// <param name="cancellationToken">Ends the process.</param>
    /// <returns>What it has written.</returns>
    public static async Task<string> RunAsync(Process process, int expectedExitCode, CancellationToken cancellationToken)
    {
        string command = $"dotnet {string.Join(' ', process.StartInfo.ArgumentList)}";
        var output = new StringBuilder();
        process.OutputDataReceived += Add;
        process.ErrorDataReceived += Add;
        process.Start();
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            lock (output) Assert.Fail($"{command} did not end:\n{output}");
        }
        lock (output)
        {
            Assert.AreEqual(expectedExitCode, process.ExitCode, $"{command}\n{output}");
            return output.ToString();
        }

        void Add(object sender, DataReceivedEventArgs line)
        {
            lock (output) output.AppendLine(line.Data);
        }
    }

    /// <summary>Creates a process that runs <c>dotnet</c>, which nobody has started yet. The same thread has to start it: see <see cref="UnblockSignals"/>.</summary>
    /// <param name="folder">The folder in which it runs.</param>
    /// <param name="arguments">The arguments.</param>
    public static Process CreateDotnet(string folder, string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = folder, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment.Remove("NUGET_PACKAGES"); // It would win against nuget.config, and the packages of the test would stay in the folder of the user.
        start.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES"); // `dotnet test` sets it, and then a node of MSBuild keeps the pipes open.
        start.Environment.Remove("NUGET_PACKAGES"); // It would replace the folder "packages" of the nuget.config, and the packages of the tests would stay in the folder of the user.
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0"; // It would be a child of the command, and end with it, in the middle of the builds of others: they fail then without a word.
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        UnblockSignals();
        return new Process { StartInfo = start };
    }

    /// <summary>Lets the processes that this thread starts get all signals.</summary>
    /// <remarks>
    /// A new process blocks the signals that the thread blocks which starts it. On macOS, the threads of the system block nearly all of them. The connections with TLS 1.3 call .NET on such a thread, and a thread
    /// of the pool that .NET creates there blocks them too. A command from it gets no Ctrl+C, and does not notice the end of what it has started itself. This can go when .NET no longer passes them on.
    /// </remarks>
    private static void UnblockSignals()
    {
        if (!OperatingSystem.IsMacOS()) return;
        const int SetMask = 3;
        int error = SetSignalMask(SetMask, 0, 0);
        Assert.AreEqual(0, error, "The signals of the thread cannot be unblocked.");
    }

    [LibraryImport("libSystem.dylib", EntryPoint = "pthread_sigmask")]
    private static partial int SetSignalMask(int how, in uint signals, nint previous);
}
