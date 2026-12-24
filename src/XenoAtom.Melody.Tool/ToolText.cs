// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Makes the text for a person from the data. What comes from a machine loses its control characters, which could change what the terminal shows.</summary>
internal static partial class ToolText
{
    /// <summary>Reads the name of a level, as somebody writes it.</summary>
    /// <param name="name">The name, or <see langword="null"/> for all messages.</param>
    /// <exception cref="MelodyDeviceException">There is no such level.</exception>
    public static LogLevel ParseLevel(string? name) => name switch
    {
        null => LogLevel.Trace,
        "warning" => LogLevel.Warn,
        _ when Enum.TryParse(name, ignoreCase: true, out LogLevel level) && Enum.IsDefined(level) => level,
        _ => throw new MelodyDeviceException($"'{name}' is not a level.", "Use trace, debug, info, warning, error or fatal."),
    };

    /// <summary>Removes what controls a terminal. Line breaks and tabs stay.</summary>
    public static string Clean(string text)
    {
        if (!text.Any(IsControl)) return text;
        return string.Concat(TerminalSequence.Replace(text, "").ReplaceLineEndings("\n").Where(static c => !IsControl(c)));
    }

    public static string Format(DeviceStatus[] devices)
    {
        if (devices.Length == 0) return "This PC knows no machine, and finds none in its network. The builder adds a virtual one when it starts it: 'dotnet run --project XenoAtom.Melody.Builder -- dev' in the folder src of Melody. 'melody usb' makes a stick for a real one.";
        string text = FormatTable(["MACHINE", "TYPE", "STATUS", "ADDRESS", "VERSION", "USED BY"],
            devices.Select(static device => new[] { device.Name, device.Type, device.Status, device.Address, device.Version ?? "", device.ClaimedBy ?? "" }));
        string[] help = devices.All(static device => device.IsPaired) ? [] : ["A PC that a machine lets in can add this one: 'melody pair show' has the command for it."];
        return Clean(string.Join('\n', [text, .. devices.SelectMany(GetProblems), .. help]));
    }

    public static string Format(DeviceStatus device) => string.Join('\n', (string[])[Format([device]), .. device.System is { } system ? ["", Format(system)] : (string[])[], .. device.SystemProblem is { } problem ? ["", Clean($"The copies of its system are not known: {problem}")] : (string[])[]]);

    public static string Format(SystemVersions system)
    {
        string text = FormatTable(["COPY", "STATE", "VERSION", "GENERATION"], system.Copies.Select(copy => new[]
        {
            copy.Copy,
            string.Join(", ", (string[])[.. copy.Copy == system.Running ? ["runs"] : (string[])[], .. copy.Copy == system.Default ? ["default"] : (string[])[], .. copy.CanStart ? [] : (string[])["cannot start"]]),
            copy.Version ?? "",
            copy.Generation ?? "",
        }));
        if (system.LastTrial is { } trial)
        {
            text += $"\nThe copy {trial.Copy} {(trial.HasFailed ? "has failed its trial of" : "is on trial since")} {FormatTime(trial.Time)}" + trial switch
            {
                { HasFailed: true } => ", so the machine has gone back to the other one.",
                { WaitsForPc: true } => ", and waits for the PC. Without it, the machine goes back to the other one.",
                _ => ". It becomes the default when everything has worked for a while, which 'melody status' shows then.",
            };
        }
        return Clean(text);
    }

    public static string Format(ImageUpdate update) => $"{Format(update.System)}\n\n{FormatTable(["PART", "SECONDS"],
        ((string, TimeSpan)[])[($"send {update.SentFiles} of 3 files", update.Send), ("check and write", update.Write), ("verify", update.Verify), ("restart until it answers", update.Restart), ("confirm", update.Confirm), ("trial until it is the default", update.Trial), ("total", update.Total)])}";

    /// <summary>Lists the PCs that a machine lets in.</summary>
    /// <param name="pcs">The PCs.</param>
    /// <param name="ownKey">The key of this PC.</param>
    public static string Format(PairedPc[] pcs, string ownKey) => Clean(FormatTable(["PC", "KEY", ""], pcs.Select(pc => new[]
    {
        pc.Name ?? "-",
        pc.Key.Length > 12 ? $"{pc.Key[..12]}\u2026" : pc.Key,
        string.Join(", ", (string[])[.. pc.Name is null ? ["has paired the machine"] : (string[])[], .. pc.Key == ownKey ? ["this PC"] : (string[])[]]),
    })));

    public static string Format(HardwareDevice[] devices) => devices.Length == 0 ? "The machine has no cards and nothing at USB." : Clean(HardwareDevice.Format(devices));

    public static string Format(MachineStart start) => Clean(string.Join('\n', [start.Status.IsOnline ? $"{start.Status.Name} runs, with Melody {start.Status.Version}." : $"{start.Status.Name}: {start.Status.Status}.", .. GetProblems(start.Status), Format(start.Messages)]));

    /// <summary>
    /// Gives a line for each machine that <c>dotnet run</c> can use: name, type, status and description. The target <c>ComputeAvailableDevices</c> of the SDK reads it. These are the ones that answer, so
    /// that nobody has to choose when it is only one. When none answers it is all, because <c>melody run</c> then tells what to do.
    /// </summary>
    public static string FormatForMSBuild(DeviceStatus[] devices) => string.Join('\n', devices.Where(device => device.IsOnline || !devices.Any(static other => other.IsOnline)).Select(static device =>
        $"{device.Name}|{device.Type}|{device.Status}|{(device.Version is { } version ? $"Melody {Clean(version).Replace('|', ' ')}" : "Melody")} at {device.Address}"));

    public static string Format(ServiceStatus[] services) => Clean(FormatTable(["SERVICE", "VERSION", "STATE", "SINCE", "PROCESS", "RESTARTS"],
        services.Select(static service => new[] { service.Id, service.Version, service.State.ToString(), FormatTime(service.Since), service.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "", service.Restarts.ToString(CultureInfo.InvariantCulture) })));

    public static string Format(ServiceReport report)
    {
        ServiceExplanation why = report.Explanation;
        ServiceStatus status = why.Status;
        var text = new StringBuilder();
        text.AppendLine(status.State switch
        {
            ServiceState.Ready => $"{status.Id} {status.Version} runs since {FormatTime(status.Since)}, as process {status.ProcessId}.",
            ServiceState.Starting => $"{status.Id} starts since {FormatTime(status.Since)}, and is not ready yet.",
            ServiceState.Stopping => $"{status.Id} is asked to end since {FormatTime(status.Since)}.",
            ServiceState.Waiting => $"{status.Id} does not run: it waits.",
            ServiceState.Backoff => $"{status.Id} does not run. It has failed, and starts again after a delay.",
            ServiceState.Failed => $"{status.Id} does not run. It has failed too often, and starts again only by hand.",
            ServiceState.Stopped when why.Reason is null => $"{status.Id} does not run. Nobody has needed it since the machine started.",
            _ => $"{status.Id} does not run since {FormatTime(status.Since)}. It starts when somebody calls it.",
        });
        if (why.Reason is not null)
        {
            text.AppendLine(why.Reason switch
            {
                "boot" => $"  It belongs to the target \"{why.RequestedBy}\".",
                "demand" => $"  {why.RequestedBy} has called it.",
                "hand" => $"  It was started by hand: {why.RequestedBy}.",
                _ => $"  It was started because of {why.Reason}: {why.RequestedBy}.",
            });
        }
        if (why.WaitsFor.Length > 0) text.AppendLine($"  It waits for: {string.Join(", ", why.WaitsFor)}.");
        if (why.WaitingConnections > 0) text.AppendLine($"  Clients that wait for it: {why.WaitingConnections}.");
        if (status.Restarts > 0) text.AppendLine($"  Starts of this version after a failure: {status.Restarts}.");
        if (why.LastFailure is not null) text.AppendLine($"  The last failure: {why.LastFailure}");
        if (report.Crash is { } crash) text.AppendLine($"  Its latest crash was at {FormatTime(crash.Time)}, {FormatReason(crash)}: 'melody crashes {crash.Id}' shows the report.");
        if (why.NextAttempt is { } next) text.AppendLine($"  The next start is at {FormatTime(next)}.");
        if (status.State is ServiceState.Backoff or ServiceState.Failed && report.Messages.Length > 0) text.AppendLine().AppendLine("Its last messages:").AppendLine(Format(report.Messages));
        if (status.State == ServiceState.Failed) text.AppendLine().AppendLine($"Start it again with 'melody services start {status.Id}'.");
        return Clean(text.ToString());
    }

    public static string Format(ServiceChange change)
    {
        string text = change.Error is { } error ? $"{change.Status.Id} does not start: {error}" : change.Status.State == ServiceState.Ready
            ? $"{change.Status.Id} {change.Status.Version} runs, as process {change.Status.ProcessId}."
            : $"{change.Status.Id}: {change.Status.State}.";
        if (change.Messages.Length > 0) text += $"\n{Format(change.Messages)}";
        if (change.Error is not null) text += $"\n'melody services why {change.Status.Id}' tells more.";
        return Clean(text);
    }

    public static string Format(ServiceSetting[] settings) => settings.Length == 0
        ? "This service has no setting."
        : Clean(FormatTable(["SETTING", "VALUE", "FROM", "DESCRIPTION"], settings.Where(static setting => setting.Name.Length > 0).Select(static setting => new[] { setting.Name, setting.Value ?? "", setting.Value is null ? "" : setting.Source, setting.Description }))
            + string.Concat(settings.Where(static setting => setting.Problem is not null).Select(static setting => $"\n\n{(setting.Name.Length > 0 ? setting.Name : "All of them")}: {setting.Problem}")));

    public static string Format(SettingChange change)
    {
        string text = change.Settings.Length == 0 ? "Nothing sets it any more." : string.Join('\n', change.Settings.Select(static setting =>
            $"{(setting.Value is null ? $"{setting.Name} has no value." : $"{setting.Name} is '{setting.Value}', from: {setting.Source}.")}{(setting.Problem is null ? string.Empty : $" {setting.Problem}")}"));
        if (Array.Exists(change.Settings, static setting => setting.Source == "command-line")) text += " A value of this machine only counts without the kernel parameter melody.set.";
        return $"{Clean(text)}\n{Format(change.Service)}";
    }

    public static string Format(LogEntry[] entries) => string.Join('\n', entries.Select(Format));

    public static string Format(LogEntry entry)
    {
        string text = Clean(entry.Exception is null ? entry.Text : $"{entry.Text}\n{entry.Exception}").TrimEnd().Replace("\n", "\n    ");
        return $"{FormatTime(entry.Time, "HH:mm:ss.fff")} {entry.Level.ToShortString(),-5} {Clean(entry.Component)}  {text}";
    }

    public static string Format(DeploymentState state)
    {
        string text = state.Result switch
        {
            DeploymentResult.Done => $"{state.Target} is deployed.",
            DeploymentResult.Undone => $"The deployment of {state.Target} failed. {state.Error}",
            _ => $"{state.Target}: {state.Step}.",
        };
        if (state.Messages.Length > 0) text += $"\n{Format(state.Messages)}";
        if (state.CrashReport is { } report) text += $"\nIt has crashed: 'melody crashes {report}' shows the report.";
        if (state is { MissingGrant: { } grant, Result: not DeploymentResult.Undone }) text += $"\nThe image has no grant for it, so it runs only until the next start of the machine. To keep it, add to the image:\n  {grant}";
        if (state.Result == DeploymentResult.Undone) text += state.Kind == DeploymentKind.Generation
            ? "\n'melody boot' and 'melody devices' show what runs now. Check the error before building and deploying System again."
            : $"\n'melody services why {state.Target}' tells what runs now. Check the error before correcting, building and deploying the service again.";
        return Clean(text);
    }

    public static string Format(InstalledPackage[] packages) => packages.Length == 0
        ? "No package is installed. The services of the image are not packages: 'melody services' shows all."
        : Clean(string.Join('\n', [FormatTable(["PACKAGE", "VERSION", "FROM", "ACCEPTED RIGHTS"], packages.Select(static package => new[] { package.Id, package.Version, package.Source, string.Join(", ", package.Accepted) })),
            .. packages.Where(static package => package.Problem is not null).Select(static package => $"{package.Id} does not run: {package.Problem}")]));

    /// <summary>Shows what a package is and what it asks for, before somebody installs it.</summary>
    public static string Format(PackageCheck check)
    {
        string text = $"{check.Id} {check.Version}, from {check.Source}{(check.InstalledVersion is { } version ? $", in the place of {version}" : "")}, asks for {(check.Rights.Length == 0 ? "no rights." : "these rights:")}";
        if (check.Rights.Length > 0) text += $"\n{FormatTable(["RIGHT", "LEVEL", "", "WHAT IT CAN DO"], check.Rights.Select(static right => new[] { right.Name, right.Level.ToString(), right.NeedsAcceptance ? "to accept" : "", right.Description }))}";
        return Clean(text);
    }

    /// <summary>Tells which rights nobody has accepted.</summary>
    public static string FormatMissing(PackageCheck check, RequestedRight[] missing) => Clean(
        $"{check.Id} {check.Version} asks for rights that nobody has accepted:\n{string.Join('\n', missing.Select(static right => $"  {right.Name} ({right.Level}): {right.Description}."))}\nNothing was installed.");

    public static string Format(UpdateState state) => Clean(state.Result switch
    {
        DeploymentResult.Done => $"Done: {state.Title}.{(state.Warning is { } warning ? $"\nWarning: {warning}" : "")}",
        DeploymentResult.Undone => $"Not done: {state.Title}. {state.Error}",
        _ => $"{state.Title}: {state.Step}.",
    });

    /// <summary>Shows the disks with the numbers from 1.</summary>
    public static string Format(DiskInfo[] disks, string[] names) => Clean(FormatTable(["", "DISK", "SIZE", ""], disks.Select((disk, index) => new[]
    {
        (index + 1).ToString(CultureInfo.InvariantCulture),
        names[index],
        disk.Bytes >= 1_000_000_000 ? $"{disk.Bytes / 1_000_000_000} GB" : $"{disk.Bytes / 1_000_000} MB", // As it is written on the disk.
        disk switch
        {
            { IsBootDisk: true } => "started from here",
            { IsReadOnly: true } => "nothing can be written to it",
            { HasSystemPartitions: true } => "prepared for Melody",
            { Content: DiskContent.Blank } => "seems to be empty",
            { Content: DiskContent.Melody } => "contains data of Melody",
            { Content: DiskContent.Damaged } => "is damaged, or has data that is not known",
            _ => "contains other data",
        },
    })));

    public static string Format(CrashInfo[] crashes) => crashes.Length == 0
        ? "The machine knows no crash."
        : Clean($"{FormatTable(["CRASH", "TIME", "WHO", "REASON", "METHOD"], crashes.Select(static crash => new[] { crash.Id, FormatTime(crash.Time), crash.Component, FormatReason(crash), crash.Method ?? "" }))}\n'melody crashes <crash>' shows the report of one.");

    public static string Format(CrashReport report) => Clean(report.Text);

    public static string Format(BootTrace trace) => Clean($"The target \"{trace.Target}\", in seconds since the start of the kernel:\n" + FormatTable(["SERVICE", "NEEDED", "STARTED", "READY", "TOOK", "BECAUSE OF"],
        trace.Services.Select(static service => new[] { service.Service, FormatSeconds(service.Requested), FormatSeconds(service.Started), FormatSeconds(service.Ready), FormatSeconds(service.Ready - service.Started), $"{service.Reason}: {service.RequestedBy}" })));

    public static string Format(ContractInfo[] contracts) => Clean(FormatTable(["CONTRACT", "VERSION", "SERVICE", "PERMISSIONS"],
        contracts.Select(static contract => new[] { contract.Name, contract.Version, contract.Provider, string.Join(", ", contract.Permissions) })));

    public static string Format(ContractDescription contract)
    {
        var text = new StringBuilder($"{contract.Name} {contract.Version}\n");
        if (contract.Description is { } description) text.AppendLine($"  {Indent(description, 2)}");
        foreach (ContractMethod method in contract.Methods)
        {
            string result = method.Kind switch
            {
                ContractMethodKind.OneWay => " (no answer)",
                ContractMethodKind.Stream => $" -> {GetTypeName(method.Result)}, {GetTypeName(method.Result)}, ...",
                _ => method.Result is null ? "" : $" -> {GetTypeName(method.Result)}",
            };
            text.AppendLine().AppendLine($"{method.Name}({string.Join(", ", method.Parameters.Select(static parameter => $"{parameter.Name}{(parameter.IsRequired ? "" : "?")}: {GetTypeName(parameter.Schema)}"))}){result}");
            if (method.Description is not null) text.AppendLine($"  {Indent(method.Description, 2)}");
            foreach (ContractParameter parameter in method.Parameters) if (parameter.Description is not null) text.AppendLine($"  {parameter.Name}: {Indent(parameter.Description, 4)}");
            if (method.Permission is not null) text.AppendLine($"  A service needs the permission {method.Permission}.");
        }

        if (contract.Schemas is { ValueKind: JsonValueKind.Object } schemas)
        {
            text.AppendLine().AppendLine("Types:");
            foreach (JsonProperty schema in schemas.EnumerateObject())
            {
                text.AppendLine(schema.Value.TryGetProperty("enum", out JsonElement values)
                    ? $"  {schema.Name}: {string.Join(" | ", values.EnumerateArray())}"
                    : schema.Value.TryGetProperty("properties", out JsonElement properties)
                        ? $"  {schema.Name}: {{ {string.Join(", ", properties.EnumerateObject().Select(static property => $"{property.Name}: {GetTypeName(property.Value)}"))} }}"
                        : $"  {schema.Name}: {GetTypeName(schema.Value)}");
            }
        }
        return Clean(text.ToString());
    }

    public static string Format(ContractAnswer answer)
    {
        if (answer.Values.Length == 0) return answer.HasMore ? "It has given nothing yet." : "It is done.";
        string text = string.Join('\n', answer.Values.Select(static value => value.ValueKind == JsonValueKind.Null ? "It is done." : JsonSerializer.Serialize(value, ToolJson.Indented.JsonElement)));
        return Clean(answer.HasMore ? $"{text}\nThere is more: '--count' and '--time' tell how much to read." : text);
    }

    /// <summary>Creates what tells the steps of a change: each one when it begins, and then every 10 percent.</summary>
    /// <param name="tell">Gets the text, such as <c>writing 40 %</c>.</param>
    public static Action<UpdateProgress> CreateProgress(Action<string> tell)
    {
        (string Step, int Tenth) last = ("", 0);
        return progress =>
        {
            if (progress.Warning is not null) tell(Clean($"Warning: {progress.Warning}"));
            (string Step, int Tenth) next = (progress.Step, progress.Percent / 10);
            if (next == last || next.Step == UpdateSteps.Done) return;
            last = next;
            tell(Clean(next.Tenth == 0 ? next.Step : $"{next.Step} {progress.Percent} %"));
        };
    }

    /// <summary>Gives a JSON Schema as a short name: <c>string?</c>, <c>ServiceStatus[]</c>.</summary>
    private static string GetTypeName(JsonElement? type)
    {
        if (type is not { ValueKind: JsonValueKind.Object } schema) return "any";
        if (schema.TryGetProperty("$ref", out JsonElement reference)) return reference.GetString()!.Split('/')[^1];
        foreach (string choice in (ReadOnlySpan<string>)["anyOf", "oneOf", "allOf"])
        {
            if (!schema.TryGetProperty(choice, out JsonElement choices)) continue;
            string[] names = [.. choices.EnumerateArray().Select(static item => GetTypeName(item))];
            return names.Contains("null") ? $"{string.Join(" | ", names.Where(static name => name != "null"))}?" : string.Join(" | ", names);
        }
        if (!schema.TryGetProperty("type", out JsonElement name)) return "any";
        string[] types = name.ValueKind == JsonValueKind.Array ? [.. name.EnumerateArray().Select(static item => item.GetString()!)] : [name.GetString()!];
        string first = types.FirstOrDefault(static item => item != "null") ?? "null";
        if (first == "array") first = $"{GetTypeName(schema.TryGetProperty("items", out JsonElement items) ? items : null)}[]";
        return types.Length > 1 && types.Contains("null") ? $"{first}?" : first;
    }

    private static IEnumerable<string> GetProblems(DeviceStatus device) =>
        [.. device.Problem is { } problem ? [problem] : (string[])[], .. (device.ServicesNotWorking ?? []).Select(service => $"{device.Name}: {service.Id} does not run ({service.State}). See 'melody services why {service.Id} --device {device.Name}'.")];

    private static string FormatTable(string[] header, IEnumerable<string[]> rows)
    {
        string[][] all = [header, .. rows.Select(static row => row.Select(static cell => cell.ReplaceLineEndings(" ")).ToArray())];
        int[] widths = [.. header.Select((_, column) => all.Max(row => row[column].Length))];
        return string.Join('\n', all.Select(row => string.Join("  ", row.Select((cell, column) => cell.PadRight(widths[column]))).TrimEnd()));
    }

    private static string FormatTable(string[] header, IEnumerable<(string Name, TimeSpan Time)> times) => FormatTable(header, times.Select(static item => new[] { item.Name, item.Time.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) }));

    private static string FormatReason(CrashInfo crash) => crash.Exception is null ? crash.Signal : $"{crash.Signal} {crash.Exception}";

    /// <summary>Gives a time of the machine in the time zone of this PC.</summary>
    private static string FormatTime(DateTimeOffset time, string format = "HH:mm:ss") =>
        time.ToLocalTime().ToString(time.ToLocalTime().Date == DateTime.Today ? format : $"yyyy-MM-dd {format}", CultureInfo.InvariantCulture);

    private static string FormatSeconds(long? microseconds) => microseconds is { } value ? (value / 1_000_000.0).ToString("0.000", CultureInfo.InvariantCulture) : "-";

    private static string Indent(string text, int count) => text.ReplaceLineEndings("\n").Replace("\n", $"\n{new string(' ', count)}");

    /// <summary>Tells also those characters that change the direction of a text, and so what a person reads.</summary>
    private static bool IsControl(char c) => (char.IsControl(c) && c is not ('\n' or '\t')) || c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069') or '\u2028' or '\u2029';

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)?|[@-Z\\-_])")]
    private static partial Regex TerminalSequence { get; }
}
