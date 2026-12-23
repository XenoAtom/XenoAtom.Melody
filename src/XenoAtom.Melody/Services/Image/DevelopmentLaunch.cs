// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// How a service starts that the paired PC has sent, or that it has started again to look into it: the profilers and the debugger of .NET can reach its process. No service of the image starts like
/// this by itself. System decides which variables and which openings of the sandbox follow from it, so nobody can ask for others.
/// </summary>
/// <param name="WaitForDebugger">Whether the service waits for a debugger before it is created.</param>
/// <param name="HotReload">What <c>dotnet watch</c> needs to change the code of the process, or <see langword="null"/> without it.</param>
public sealed record DevelopmentLaunch(bool WaitForDebugger = false, HotReloadSettings? HotReload = null);

/// <summary>What <c>dotnet watch</c> needs in the process of a service.</summary>
/// <param name="Agent">The library that applies the changes. It is one of the files of the deployment, and this is its path there.</param>
/// <param name="Key">The public key of <c>dotnet watch</c>, as Base64. The agent proves with it that it knows whom it talks to.</param>
public sealed record HotReloadSettings(string Agent, string Key)
{
    private const int MaxKeyLength = 4096;

    /// <summary>Finds what is wrong with the settings, which become variables of a process.</summary>
    /// <returns>A sentence, or <see langword="null"/>. The members can have any value, also <see langword="null"/>.</returns>
    internal string? FindProblem()
    {
        // A colon would name a second library.
        if (Agent is null || !ServiceEntry.IsValidPath(Agent) || Agent[0] == '/' || Agent.Contains(':') || !Agent.EndsWith(".dll", StringComparison.Ordinal))
            return "The agent of Hot Reload has to be a library (.dll) of the service, with a relative path without a colon.";
        return Key is { Length: > 0 and <= MaxKeyLength } && Key.All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=') ? null : $"The key for Hot Reload has to be Base64, with at most {MaxKeyLength} characters.";
    }
}
