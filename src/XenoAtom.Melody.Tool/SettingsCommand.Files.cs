// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

/// <summary>What has become of one group of a file, or what would become of it.</summary>
/// <param name="Group">The name of the group.</param>
/// <param name="Outcome">The end of its change, or <see langword="null"/>.</param>
/// <param name="Preview">What would change, or <see langword="null"/>.</param>
/// <param name="Error">Why there is none of both, or <see langword="null"/>.</param>
internal sealed record AppliedSettings(
    string Group,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SettingsOutcome? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SettingsPreview? Preview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolError? Error = null);

// What a machine sets, as a file: to keep it, to bring it to another machine, or to change it in an editor.
internal static partial class SettingsCommand
{
    /// <summary>Writes what this machine sets.</summary>
    /// <param name="run">The run.</param>
    /// <param name="names">The groups, or none for each group for which the machine sets something.</param>
    /// <param name="file">The file to write, or <see langword="null"/> for the output.</param>
    public static Task<int> ExportAsync(ToolRun run, IReadOnlyList<string> names, string? file) => RunAsync(run, async device =>
    {
        bool isNamed = names.Count > 0;
        var groups = new Dictionary<string, JsonObject>();
        var notices = new HashSet<string>();
        foreach (string name in isNamed ? names.Distinct() : (await device.ListSettingsGroupsAsync(run.CancellationToken)).Select(static group => group.Name))
        {
            SettingsState state = await device.GetSettingsAsync(name, run.CancellationToken);
            JsonObject overrides = ReadOverrides(state);
            if (isNamed || overrides.Count > 0) groups.Add(name, overrides);

            // It can tell why the machine sets nothing, for example because it cannot save anything.
            if (overrides.Count == 0 && state.Notice is { } notice && notices.Add(notice)) run.Tell(ToolText.Clean(notice));
        }

        byte[] json = [.. SettingsFile.Write(groups, isReadable: true), (byte)'\n'];
        if (file is null)
        {
            run.WriteRaw(Encoding.UTF8.GetString(json));
            return 0;
        }
        await File.WriteAllBytesAsync(file, json, run.CancellationToken);
        run.Tell(groups.Count == 0 ? $"This machine sets nothing, and {file} says so." : $"{file} has what this machine sets for {string.Join(", ", groups.Keys)}.");
        return 0;
    });

    /// <summary>Gives each group of a file exactly the settings that the file has for it. Each group is a change of its own, so one that fails does not stop the others.</summary>
    /// <param name="run">The run.</param>
    /// <param name="file">The file.</param>
    /// <param name="isDryRun">Whether to show only what would change.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static async Task<int> ApplyAsync(ToolRun run, string file, bool isDryRun, string? reason)
    {
        Dictionary<string, JsonObject> groups;
        try
        {
            groups = SettingsFile.Read(await File.ReadAllBytesAsync(file, run.CancellationToken));
        }
        catch (InvalidDataException exception)
        {
            throw new MelodyDeviceException($"{file} cannot be applied, so nothing was changed. {exception.Message}", "'melody settings export' writes such a file.", exception);
        }

        return await RunAsync(run, async device =>
        {
            SettingsGroup[] known = await device.ListSettingsGroupsAsync(run.CancellationToken);
            var results = new List<AppliedSettings>();
            bool isGood = true, isLost = false;
            try
            {
                foreach ((string group, JsonObject overrides) in groups.OrderBy(item => CanLoseConnection(FindRisk(known, item.Key)))) await ApplyOneAsync(group, overrides.ToJsonString());
            }
            finally
            {
                // Also after Ctrl+C, somebody has to know which groups are saved.
                if (run.Options.IsJson) run.Write([.. results], ToolJson.Indented.AppliedSettingsArray, static _ => "");
            }
            if (groups.Count == 0) run.Tell($"{file} has no groups, so nothing was changed.");
            return isGood ? 0 : 1;

            async Task ApplyOneAsync(string group, string overrides)
            {
                string? risk = FindRisk(known, group);
                SettingsState? before = null;
                AppliedSettings result;
                try
                {
                    if (isLost)
                    {
                        result = new AppliedSettings(group, Error: new ToolError("This group was not tried, because of the error before.", "Do the same again when the machine can be used. It does not change again what is saved already."));
                    }
                    else if (isDryRun)
                    {
                        result = new AppliedSettings(group, Preview: await device.PreviewSettingsAsync(group, overrides, run.CancellationToken));
                    }
                    else
                    {
                        run.Tell($"Changing {ToolText.Clean(group)}:");
                        before = await device.GetSettingsAsync(group, run.CancellationToken);
                        SettingsOutcome? outcome = await ReplaceAsync(run, device, before, risk, overrides, reason);
                        result = outcome is null ? new AppliedSettings(group, Error: new ToolError(NobodyIsAsked, "")) : new AppliedSettings(group, outcome);
                    }
                }
                catch (JsonRpcException exception)
                {
                    isLost = exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded;
                    result = Fail(await ExplainAsync(exception, device, run.CancellationToken));
                }
                catch (MelodyDeviceException exception)
                {
                    // Without a person who sees the screen, only this group cannot change. Otherwise the connection is lost, or somebody else has claimed the machine.
                    isLost = !NeedsPersonAtScreen(run, risk);
                    result = Fail(exception);
                }
                isGood &= result is { Preview.Problems.Length: 0 } || IsSaved(result.Outcome);
                results.Add(result);
                if (!run.Options.IsJson) run.WriteRaw($"{(results.Count > 1 ? "\n" : "")}{ToolText.Format(result, before)}\n");

                AppliedSettings Fail(MelodyDeviceException exception) => new(group, Error: new ToolError(exception.Message, exception.NextStep));
            }
        });
    }

    /// <summary>Opens what this machine sets for a group in the editor of the person, and applies what the person saves. When somebody changes the group meanwhile, the machine refuses it.</summary>
    /// <param name="run">The run.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static Task<int> OpenEditorAsync(ToolRun run, string group, string? reason) => RunAsync(run, async device =>
    {
        if (!run.CanAsk) throw new MelodyDeviceException("Only a person at a terminal can use an editor.", "A script can use 'melody settings export' and 'melody settings apply'.");
        SettingsState before = await device.GetSettingsAsync(group, run.CancellationToken);
        string? risk = FindRisk(await device.ListSettingsGroupsAsync(run.CancellationToken), group);
        byte[] original = [.. SettingsFile.Write(new Dictionary<string, JsonObject> { [group] = ReadOverrides(before) }, isReadable: true), (byte)'\n'];

        // Only this user can read the folder.
        string folder = Directory.CreateTempSubdirectory("melody-settings-").FullName, file = Path.Combine(folder, $"{group}.json");
        bool isSaved = false;
        try
        {
            await File.WriteAllBytesAsync(file, original, run.CancellationToken);
            while (true)
            {
                await RunEditorAsync(file);
                run.CancellationToken.ThrowIfCancellationRequested();
                byte[] edited = await File.ReadAllBytesAsync(file, run.CancellationToken);
                if (edited.AsSpan().SequenceEqual(original))
                {
                    run.Tell("Nothing was changed.");
                    return 0;
                }

                string problem;
                try
                {
                    Dictionary<string, JsonObject> groups = SettingsFile.Read(edited);
                    if (groups.Count != 1 || !groups.TryGetValue(group, out JsonObject? overrides)) throw new InvalidDataException($"The file needs exactly the group {group}.");
                    SettingsOutcome? outcome = await ReplaceAsync(run, device, before, risk, overrides.ToJsonString(), reason);
                    if (outcome is not { Problems.Length: > 0 })
                    {
                        isSaved = IsSaved(outcome);
                        return WriteOutcome(run, before, outcome);
                    }
                    problem = ToolText.Format(outcome, before);
                }
                catch (InvalidDataException exception)
                {
                    problem = $"Nothing was changed. {exception.Message}";
                }
                run.Tell(problem);
                if (!await run.AskAsync("Open the editor again?")) return 1;
            }
        }
        finally
        {
            if (isSaved || !File.Exists(file) || File.ReadAllBytes(file).AsSpan().SequenceEqual(original)) Directory.Delete(folder, recursive: true);
            else run.Tell($"Your text is still in {file}. Delete it when you do not need it any more.");
        }
    });

    /// <summary>Replaces all that this machine sets for a group.</summary>
    private static Task<SettingsOutcome?> ReplaceAsync(ToolRun run, MelodyDevice device, SettingsState before, string? risk, string overrides, string? reason) => FollowAsync(run, device, before.Group, risk,
        options => device.ApplySettingsAsync(before.Group, before.View, overrides, options, run.CancellationToken),
        () => device.ProposeApplySettingsAsync(before.Group, before.View, overrides, reason, run.CancellationToken), reason);

    /// <summary>Gets whether a change can cut the connection. Then it comes after the others, which could not be made any more. A later version of Melody can have a risk that this one does not know.</summary>
    private static bool CanLoseConnection(string? risk) => risk is not (null or nameof(SettingRisk.None) or nameof(SettingRisk.LosesScreen) or nameof(SettingRisk.WeakensSecurity));

    /// <summary>Reads what this machine sets.</summary>
    /// <exception cref="MelodyDeviceException">The machine cannot tell it. Without this error, a file would say that it sets nothing.</exception>
    private static JsonObject ReadOverrides(SettingsState state)
    {
        JsonObject overrides = JsonNode.Parse(state.Overrides) as JsonObject ?? [];
        return overrides.Count > 0 || Array.Find(state.Problems, static problem => problem.Path.Length == 0) is not { } problem ? overrides
            : throw new MelodyDeviceException($"It is not certain what this machine sets for {state.Group}. {problem.Text}", $"'melody settings get {state.Group}' shows this group. An export without it needs the names of the others.");
    }

    /// <summary>Runs the editor of the person until it ends.</summary>
    /// <exception cref="MelodyDeviceException">It has failed.</exception>
    private static async Task RunEditorAsync(string file)
    {
        string editor = FindVariable("VISUAL") ?? FindVariable("EDITOR") ?? (OperatingSystem.IsWindows() ? "notepad" : "vi");

        // The variable can have options, as in "code --wait", so the shell reads it. The shell gets the name of the file as an argument, which it does not read.
        ProcessStartInfo start = OperatingSystem.IsWindows() ? new("cmd.exe", $"/d /s /c \"{editor} \"{file}\"\"") : new("/bin/sh", ["-c", $"{editor} \"$@\"", editor, file]);
        using Process process = Process.Start(start)!;

        // The editor has the terminal, so it also gets Ctrl+C. Without it, the work of the person would be lost.
        await process.WaitForExitAsync(CancellationToken.None);
        if (process.ExitCode != 0) throw new MelodyDeviceException($"The editor '{editor}' has ended with the code {process.ExitCode}, so nothing was changed.", "The variable VISUAL or EDITOR names the editor. It has to wait until you close the file, as 'code --wait' does.");

        static string? FindVariable(string name) => Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
    }
}
