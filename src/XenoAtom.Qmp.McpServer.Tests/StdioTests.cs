// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text.Json;

namespace XenoAtom.Qmp.McpServer.Tests;

[TestClass]
public sealed class StdioTests
{
    [TestMethod]
    [DataRow("--help")]
    [DataRow("--not-a-valid-option")]
    public async Task CommandLineOutput_IsStderrOnly(string argument)
    {
        using var process = StartServer(argument);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        Task<string> stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            Assert.AreEqual(string.Empty, await stdout);
            Assert.IsFalse(string.IsNullOrWhiteSpace(await stderr));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    [TestMethod]
    public async Task InitializeAndToolList_EmitOnlyJsonRpcFrames()
    {
        using var process = StartServer();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task<string> stderr = process.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"qmp-stdio-test","version":"1"}}}""");
            await process.StandardInput.FlushAsync(cts.Token);
            using JsonDocument init = await ReadResponseAsync(process, 1, cts.Token);
            Assert.IsTrue(init.RootElement.GetProperty("result").TryGetProperty("serverInfo", out _));
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""");
            await process.StandardInput.FlushAsync(cts.Token);
            using JsonDocument tools = await ReadResponseAsync(process, 2, cts.Token);
            Assert.IsTrue(tools.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Any(tool => tool.GetProperty("name").GetString() == "vm_status"));
            process.StandardInput.Close();
            await process.WaitForExitAsync(cts.Token);
            string tail = await process.StandardOutput.ReadToEndAsync(cts.Token);
            foreach (string line in tail.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var frame = JsonDocument.Parse(line);
                Assert.AreEqual("2.0", frame.RootElement.GetProperty("jsonrpc").GetString());
            }
            await stderr;
            Assert.AreEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static Process StartServer(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(typeof(MelodyMcpTools).Assembly.Location);
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Failed to start MCP server.");
    }

    private static async Task<JsonDocument> ReadResponseAsync(Process process, int id, CancellationToken token)
    {
        while (true)
        {
            string? line = await process.StandardOutput.ReadLineAsync(token);
            Assert.IsNotNull(line);
            JsonDocument doc = JsonDocument.Parse(line);
            Assert.AreEqual("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
            if (doc.RootElement.TryGetProperty("id", out var responseId) && responseId.TryGetInt32(out int actual) && actual == id)
                return doc;
            doc.Dispose();
        }
    }
}
