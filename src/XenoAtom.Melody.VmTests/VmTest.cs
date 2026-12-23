// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Base class of the tests that start a virtual machine.
/// </summary>
/// <remarks>
/// The tests are inconclusive without QEMU. A test that fails leaves the console and the last screen of its machines in
/// <c>out/vm-tests/tests/&lt;class&gt;.&lt;test&gt;/</c>, and shows them with its result.
/// </remarks>
[TestCategory("VM")]
public abstract class VmTest
{
    /// <summary>
    /// Gets or sets the context of the test.
    /// </summary>
    public TestContext TestContext { get; set; } = null!;

    /// <summary>
    /// Creates the folder of the test.
    /// </summary>
    [TestInitialize]
    public void BeginVmTest()
    {
        if (VmRun.WhyUnavailable() is { } reason) Assert.Inconclusive(reason);
        VmTestFolder.Create(TestContext);
    }

    /// <summary>
    /// Ends the machines of the test, and keeps what explains a failure.
    /// </summary>
    [TestCleanup]
    public async Task EndVmTestAsync()
    {
        if (VmTestFolder.Find(TestContext) is { } folder) await folder.EndAsync();
    }

    /// <summary>
    /// Waits until the crash service has certain reports. System gives it a part of them only after the process has ended.
    /// </summary>
    /// <param name="service">The crash service.</param>
    /// <param name="condition">Whether these are all.</param>
    protected Task<CrashInfo[]> WaitForCrashesAsync(ICrash service, Func<CrashInfo[], bool> condition) => RetryAsync("the crash reports", async cancellationToken =>
    {
        CrashInfo[] crashes = await service.ListAsync(cancellationToken);
        return (condition(crashes), crashes);
    });

    /// <summary>
    /// Reads a whole crash report.
    /// </summary>
    protected static async Task<string> ReadReportAsync(ICrash service, CrashInfo crash)
    {
        var text = new StringBuilder();
        await foreach (string part in service.ReadReportAsync(crash.Id)) text.Append(part);
        return text.ToString();
    }

    /// <summary>
    /// Reads the log.
    /// </summary>
    protected Task<List<LogEntry>> ReadAsync(ILog log, LogQuery query) => RetryAsync("the messages", async cancellationToken =>
    {
        var entries = new List<LogEntry>();
        await foreach (LogEntry entry in log.QueryAsync(query, cancellationToken)) entries.Add(entry);
        return (true, entries);
    });

    /// <summary>
    /// Asks services until they give the answer that the test waits for. A service that crashes during the answer is unavailable, and the next call starts it.
    /// </summary>
    /// <param name="what">What the test waits for, for the message of a failure.</param>
    /// <param name="attempt">Asks once. It returns whether the answer is the right one.</param>
    /// <returns>The right answer.</returns>
    /// <exception cref="AssertFailedException">It did not come in a minute.</exception>
    protected async Task<T> RetryAsync<T>(string what, Func<CancellationToken, Task<(bool IsDone, T Value)>> attempt)
    {
        TimeSpan limit = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(limit);
        string last = "no answer";
        try
        {
            while (true)
            {
                try
                {
                    (bool isDone, T value) = await attempt(timeout.Token);
                    if (isDone) return value;
                    last = value is Array array ? $"[{string.Join(", ", array.Cast<object>())}]" : $"{value}";
                }
                catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded)
                {
                    last = exception.Message;
                }
                await Task.Delay(50, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!TestContext.CancellationToken.IsCancellationRequested)
        {
            throw new AssertFailedException($"Waited {limit.TotalSeconds:0} s for {what}. The last answer: {last}");
        }
    }
}
