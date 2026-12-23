// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>What failed, and what to do next.</summary>
internal sealed record ToolError(string Error, string NextStep);

/// <summary>The results of the commands and of the MCP tools. Both write the same data.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(BootTrace))]
[JsonSerializable(typeof(ConsoleText))]
[JsonSerializable(typeof(ContractAnswer))]
[JsonSerializable(typeof(ContractDescription))]
[JsonSerializable(typeof(ContractInfo[]))]
[JsonSerializable(typeof(DeploymentState))]
[JsonSerializable(typeof(DeviceStatus))]
[JsonSerializable(typeof(DeviceStatus[]))]
[JsonSerializable(typeof(LogEntry))]
[JsonSerializable(typeof(LogEntry[]))]
[JsonSerializable(typeof(ServiceChange))]
[JsonSerializable(typeof(ServiceReport))]
[JsonSerializable(typeof(ServiceStatus[]))]
[JsonSerializable(typeof(ToolError))]
internal sealed partial class ToolJson : JsonSerializerContext
{
    /// <summary>Gets the types for a person or a script: with line breaks, and letters as they are.</summary>
    public static ToolJson Indented => field ??= Create(isIndented: true);

    /// <summary>Gets the types with one line for each value.</summary>
    public static ToolJson Lines => field ??= Create(isIndented: false);

    private static ToolJson Create(bool isIndented) => new(new JsonSerializerOptions(Default.Options) { WriteIndented = isIndented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
