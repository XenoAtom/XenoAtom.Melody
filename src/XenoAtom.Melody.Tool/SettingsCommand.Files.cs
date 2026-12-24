// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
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
/// <param name="Error">Why the group has no outcome or preview, or <see langword="null"/>.</param>
internal sealed record AppliedSettings(
    string Group,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SettingsOutcome? Outcome = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SettingsPreview? Preview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ToolError? Error = null);

// What a machine sets, as a file: to keep it, to bring it to another machine, or to change it in an editor.
internal static partial class SettingsCommand
{
    // The first partition has its own limit based on the image. An external file has no trusted group count.
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const string TooLarge = "The settings file is too large. It can contain at most 16 MiB.";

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
        if (json.Length > MaxFileBytes) throw new MelodyDeviceException(TooLarge, "Export fewer groups at a time.");
        if (file is null)
        {
            run.WriteRaw(Encoding.UTF8.GetString(json));
            return 0;
        }
        run.CancellationToken.ThrowIfCancellationRequested();
        MelodyHome.WritePrivateFile(file, json);
        run.Tell(ToolText.Clean(groups.Count == 0 ? $"This machine sets nothing, and {file} says so." : $"{file} has what this machine sets for {string.Join(", ", groups.Keys)}."));
        return 0;
    });

    /// <summary>Replaces the overrides of each group in the file. A refusal affects only that group. A lost connection, an unknown outcome or cancellation stops the remaining changes.</summary>
    /// <param name="run">The run.</param>
    /// <param name="file">The file.</param>
    /// <param name="isDryRun">Whether to show only what would change.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static async Task<int> ApplyAsync(ToolRun run, string file, bool isDryRun, string? reason)
    {
        Dictionary<string, JsonObject> groups;
        try
        {
            groups = SettingsFile.Read(await ReadFileAsync(file, run.CancellationToken));
        }
        catch (InvalidDataException exception)
        {
            throw new MelodyDeviceException($"{file} cannot be applied, so nothing was changed. {exception.Message}", "'melody settings export' writes such a file.", exception);
        }

        var results = new List<AppliedSettings>();
        if (groups.Count == 0)
        {
            run.Tell(ToolText.Clean($"{file} has no groups, so nothing was changed."));
            return Finish();
        }

        ToolError? notTried = null;
        MelodyDevice device;
        SettingsGroup[] known;
        try
        {
            device = await run.ConnectAsync();
            known = await device.ListSettingsGroupsAsync(run.CancellationToken);
        }
        catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
        {
            return SkipAll(Cancelled());
        }
        catch (MelodyDeviceException exception)
        {
            return SkipAll(new ToolError($"This group was not tried. {exception.Message}", exception.NextStep));
        }
        catch (JsonRpcException exception) when (run.Device is { } connected)
        {
            MelodyDeviceException error = await ExplainAsync(exception, connected, run.CancellationToken);
            return SkipAll(new ToolError($"This group was not tried. {error.Message}", error.NextStep));
        }

        foreach ((string group, JsonObject values) in groups.OrderBy(item => CanLoseConnection(FindRisk(known, item.Key))))
        {
            if (notTried is not null)
            {
                Report(new AppliedSettings(group, Error: notTried));
                continue;
            }

            string? risk = FindRisk(known, group);
            SettingsState? before = null;
            AppliedSettings result;
            try
            {
                run.CancellationToken.ThrowIfCancellationRequested();
                string overrides = ForRequest(values);
                if (isDryRun) result = new AppliedSettings(group, Preview: await device.PreviewSettingsAsync(group, overrides, run.CancellationToken));
                else
                {
                    run.Tell($"Changing {group}:");
                    before = await device.GetSettingsAsync(group, run.CancellationToken);
                    SettingsOutcome? outcome = await ReplaceAsync(run, device, before, risk, overrides, reason);
                    result = outcome is null ? new AppliedSettings(group, Error: new ToolError(NobodyIsAsked, "")) : new AppliedSettings(group, outcome);
                    if (outcome is { IsUnknown: true } or { Change.Result: SettingsResult.Running })
                        notTried = new ToolError($"This group was not tried because the result for {group} is not known.", $"Check 'melody settings get {group}' before trying again.");
                }
            }
            catch (JsonRpcException exception)
            {
                result = Fail(await ExplainAsync(exception, device, run.CancellationToken), exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded);
            }
            catch (MelodyDeviceException exception)
            {
                // A missing screen confirmation affects only this group. A lost connection or a competing claim affects all remaining groups.
                result = Fail(exception, !NeedsPersonAtScreen(run, risk));
            }
            catch (InvalidDataException exception)
            {
                result = new AppliedSettings(group, Error: new ToolError(exception.Message, "Reduce the size of this group."));
            }
            catch (OperationCanceledException) when (run.CancellationToken.IsCancellationRequested)
            {
                notTried = Cancelled();
                result = new AppliedSettings(group, Error: before is null ? notTried :
                    new ToolError("The command was cancelled. The result of this change is not known.", $"Check 'melody settings get {group}' before trying again."));
            }
            Report(result, before);

            AppliedSettings Fail(MelodyDeviceException exception, bool stop)
            {
                if (stop) notTried = new ToolError($"This group was not tried because the command stopped at {group}.", "Try again when the machine is available.");
                return new AppliedSettings(group, Error: new ToolError(exception.Message, exception.NextStep));
            }
        }

        return Finish();

        static ToolError Cancelled() => new("This group was not tried because the command was cancelled.", "");

        int SkipAll(ToolError error)
        {
            foreach (string group in groups.Keys) Report(new AppliedSettings(group, Error: error));
            return Finish();
        }

        void Report(AppliedSettings result, SettingsState? before = null)
        {
            results.Add(result);
            if (!run.Options.IsJson) run.WriteRaw($"{(results.Count > 1 ? "\n" : "")}{ToolText.Format(result, before)}\n");
        }

        int Finish()
        {
            if (run.Options.IsJson) run.Write([.. results], ToolJson.Indented.AppliedSettingsArray, static _ => "");
            return results.TrueForAll(static result => result is { Preview.Problems.Length: 0 } || IsSaved(result.Outcome)) ? 0 : 1;
        }
    }

    /// <summary>Opens what this machine sets for a group in the editor of the person, and applies what the person saves. When somebody changes the group meanwhile, the machine refuses it.</summary>
    /// <param name="run">The run.</param>
    /// <param name="group">The name of the group.</param>
    /// <param name="reason">Why, for the history, or <see langword="null"/>.</param>
    public static Task<int> OpenEditorAsync(ToolRun run, string group, string? reason) => RunAsync(run, async device =>
    {
        if (!run.CanAsk) throw new MelodyDeviceException("Only a person at a terminal can use an editor.", "A script can use 'melody settings export' and 'melody settings apply'.");
        if (!ServiceName.IsValid(group)) throw new MelodyDeviceException("The group name is invalid.", "'melody settings' lists the groups.");
        SettingsState before = await device.GetSettingsAsync(group, run.CancellationToken);
        string? risk = FindRisk(await device.ListSettingsGroupsAsync(run.CancellationToken), group);
        byte[] original = [.. SettingsFile.Write(new Dictionary<string, JsonObject> { [group] = ReadOverrides(before) }, isReadable: true), (byte)'\n'];

        // Only this user can read the folder.
        string folder = Directory.CreateTempSubdirectory("melody-settings-").FullName, file = Path.Combine(folder, $"settings-{group}.json");
        bool canDelete = true;
        try
        {
            run.CancellationToken.ThrowIfCancellationRequested();
            MelodyHome.WritePrivateFile(file, original);
            canDelete = false;
            while (true)
            {
                await RunEditorAsync(file);
                run.CancellationToken.ThrowIfCancellationRequested();
                string problem;
                try
                {
                    byte[] edited = await ReadFileAsync(file, run.CancellationToken);
                    if (edited.AsSpan().SequenceEqual(original))
                    {
                        canDelete = true;
                        run.Tell("Nothing was changed.");
                        return 0;
                    }
                    Dictionary<string, JsonObject> groups = SettingsFile.Read(edited);
                    if (groups.Count != 1 || !groups.TryGetValue(group, out JsonObject? overrides)) throw new InvalidDataException($"The file needs exactly the group {group}.");
                    SettingsOutcome? outcome = await ReplaceAsync(run, device, before, risk, ForRequest(overrides), reason);
                    if (outcome is not { Problems.Length: > 0 })
                    {
                        canDelete = IsSaved(outcome);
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
            if (canDelete || IsUnchanged(file, original)) Directory.Delete(folder, recursive: true);
            else if (File.Exists(file)) run.Tell($"Your text is still in {file}. Delete it when you do not need it any more.");
            else run.Tell($"The editor did not leave the file in place. Check {folder} for a backup.");
        }
    });

    /// <summary>Reads a file from outside. It can be a pipe, which does not tell its length.</summary>
    /// <exception cref="InvalidDataException">The file is too large.</exception>
    private static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream file = File.OpenRead(path);
        using var content = new MemoryStream();
        byte[] buffer = new byte[64 * 1024];
        while (await file.ReadAsync(buffer, cancellationToken) is > 0 and int count)
        {
            if (content.Length + count > MaxFileBytes) throw new InvalidDataException(TooLarge);
            content.Write(buffer, 0, count);
        }
        return content.ToArray();
    }

    // After an editor failure or Ctrl+C the file may be missing, unreadable or much larger than the original. Never lose the edits or hide the first error.
    private static bool IsUnchanged(string path, byte[] original)
    {
        try
        {
            using FileStream file = File.OpenRead(path);
            if (file.Length != original.Length) return false;
            byte[] content = new byte[original.Length];
            file.ReadExactly(content);
            return content.AsSpan().SequenceEqual(original);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string ForRequest(JsonObject values)
    {
        string json = values.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > SettingsChecker.MaxBytes || JsonEncodedText.Encode(json, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes.Length > SettingsChecker.MaxBytes)
            throw new InvalidDataException("This group is too large. Its settings must fit in 48 KiB including JSON escapes.");
        return json;
    }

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
        if (state.IsUncertain)
            throw new MelodyDeviceException($"It is not certain what this machine sets for {state.Group}. {Array.Find(state.Problems, static problem => problem.Path.Length == 0)?.Text}", $"'melody settings get {state.Group}' shows this group. An export without it needs the names of the others.");
        return JsonNode.Parse(state.Overrides) as JsonObject ?? throw new MelodyDeviceException($"The machine did not return the saved settings of {state.Group}.", "Check the version of the machine.");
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
