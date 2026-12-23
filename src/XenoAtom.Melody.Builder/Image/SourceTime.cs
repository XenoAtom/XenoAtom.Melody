// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel;
using System.Globalization;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>Finds the time of the source of an image, which System gives to the services. It is not the time of the build, because the same source has to give the same image.</summary>
internal static class SourceTime
{
    /// <summary>The usual variable for builds that can be repeated: the seconds since 1970.</summary>
    internal const string Variable = "SOURCE_DATE_EPOCH";

    /// <summary>The time when nothing gives a better one. It is before the first image that needs it.</summary>
    internal static readonly DateTimeOffset Unknown = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Reads the time from the variable, otherwise from the last commit of the repository that contains the project of the image.</summary>
    /// <param name="projectPath">The project of the image.</param>
    /// <param name="variable">The value of <see cref="Variable"/>, or <see langword="null"/>.</param>
    /// <param name="logger">Hears that there is neither of the two.</param>
    /// <param name="cancellationToken">Ends the process of git.</param>
    /// <returns>The time in UTC, in full seconds. <see cref="Unknown"/> without a variable and a commit.</returns>
    /// <exception cref="InvalidDataException">The variable is not a time.</exception>
    internal static async Task<DateTimeOffset> ReadAsync(string projectPath, string? variable, Logger logger, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(variable)) return Parse(variable) ?? throw new InvalidDataException($"The environment variable {Variable} is '{variable}'. It has to be a number of seconds since 1970.");

        string problem;
        try
        {
            string commit = await NativeAotCrossBuilder.RunProcessAsync("git", ["log", "-1", "--no-show-signature", "--format=%ct"], Path.GetDirectoryName(Path.GetFullPath(projectPath))!, null, cancellationToken).ConfigureAwait(false);
            if (Parse(commit) is { } time) return time;
            problem = $"git answered '{commit.Trim()}'";
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            problem = exception.Message;
        }
        logger.Warn($"The image gets the time {Unknown:yyyy-MM-dd}, because the last commit is not known: {problem}");
        return Unknown;
    }

    private static DateTimeOffset? Parse(string text) =>
        long.TryParse(text.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
}
