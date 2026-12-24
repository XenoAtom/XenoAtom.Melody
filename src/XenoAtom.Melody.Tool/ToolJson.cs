// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Tool.Mcp;

namespace XenoAtom.Melody.Tool;

/// <summary>What failed, and what to do next.</summary>
internal sealed record ToolError(string Error, string NextStep)
{
    /// <summary>Makes an exception understandable.</summary>
    /// <param name="exception">What an action has thrown.</param>
    /// <param name="device">The machine that was used, or <see langword="null"/>.</param>
    /// <returns>The error, or <see langword="null"/> for a fault of this program.</returns>
    public static ToolError? Create(Exception exception, MelodyDevice? device) => exception switch
    {
        MelodyDeviceException known => new ToolError(known.Message, known.NextStep),
        JsonRpcException call when device is not null && device.Explain(call) is var known => new ToolError(known.Message, known.NextStep),
        IOException or UnauthorizedAccessException => new ToolError(exception.Message, "Check the file and its access."),
        ArgumentException => new ToolError(exception.Message, "Correct this value."),
        _ => null,
    };
}

/// <summary>A picture of the screen that is in a file now.</summary>
internal sealed record Screenshot(
    string File,
    int Width,
    int Height,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? IsQuiet,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WhyQemu);

/// <summary>The results of the commands and of the MCP tools. Both write the same data.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AddedPc))]
[JsonSerializable(typeof(BootTrace))]
[JsonSerializable(typeof(ConsoleText))]
[JsonSerializable(typeof(ContractAnswer))]
[JsonSerializable(typeof(ContractDescription))]
[JsonSerializable(typeof(ContractInfo[]))]
[JsonSerializable(typeof(CrashInfo[]))]
[JsonSerializable(typeof(CrashReport))]
[JsonSerializable(typeof(DeploymentState))]
[JsonSerializable(typeof(DeviceStatus))]
[JsonSerializable(typeof(DeviceStatus[]))]
[JsonSerializable(typeof(HardwareDevice[]))]
[JsonSerializable(typeof(ImageUpdate))]
[JsonSerializable(typeof(InstalledPackage[]))]
[JsonSerializable(typeof(LogEntry))]
[JsonSerializable(typeof(LogEntry[]))]
[JsonSerializable(typeof(MachineStart))]
[JsonSerializable(typeof(McpAnswer))]
[JsonSerializable(typeof(McpError))]
[JsonSerializable(typeof(McpScreen))]
[JsonSerializable(typeof(McpSettings))]
[JsonSerializable(typeof(OpenPort))]
[JsonSerializable(typeof(PairedPc[]))]
[JsonSerializable(typeof(PcIdentity))]
[JsonSerializable(typeof(RecordedTrace))]
[JsonSerializable(typeof(Screenshot))]
[JsonSerializable(typeof(ServiceChange))]
[JsonSerializable(typeof(ServiceReport))]
[JsonSerializable(typeof(ServiceSetting[]))]
[JsonSerializable(typeof(ServiceStatus[]))]
[JsonSerializable(typeof(SettingChange))]
[JsonSerializable(typeof(SettingsGroup[]))]
[JsonSerializable(typeof(SettingsOutcome))]
[JsonSerializable(typeof(SettingsProposal[]))]
[JsonSerializable(typeof(SettingsRevision[]))]
[JsonSerializable(typeof(SettingsView))]
[JsonSerializable(typeof(StickImage))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(SystemVersions))]
[JsonSerializable(typeof(ToolError))]
[JsonSerializable(typeof(UpdateState))]
internal sealed partial class ToolJson : JsonSerializerContext
{
    /// <summary>Gets the types for a person or a script: with line breaks, and letters as they are.</summary>
    public static ToolJson Indented => field ??= Create(isIndented: true);

    /// <summary>Gets the types with one line for each value.</summary>
    public static ToolJson Lines => field ??= Create(isIndented: false);

    /// <summary>Reads the parameters of a method as somebody writes them.</summary>
    /// <returns>The parameters, or <see langword="null"/> when there are none.</returns>
    /// <exception cref="MelodyDeviceException">It is not JSON.</exception>
    public static JsonElement? ParseParameters(string? text)
    {
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : System.Text.Json.JsonElement.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new MelodyDeviceException($"The parameters are not JSON: {exception.Message}", """Give an object, such as { "service": "melody.log" }. When a shell changes the quotes, give - and write the object to the standard input.""", exception);
        }
    }

    private static ToolJson Create(bool isIndented) => new(new JsonSerializerOptions(Default.Options) { WriteIndented = isIndented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
