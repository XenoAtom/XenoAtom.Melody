// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.RegularExpressions;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The console decides whether a test passes, so it is tested without a machine.
/// </summary>
[TestClass]
public sealed class VmConsoleTests
{
    private readonly string _logPath = Path.Combine(Path.GetTempPath(), $"melody-console-{Guid.NewGuid():N}.log");

    [TestCleanup]
    public void DeleteLog() => File.Delete(_logPath);

    [TestMethod]
    public async Task WaitFor_ContinuesAfterTheLastMatch()
    {
        Write("start\r\nready #1\r\nready #2\r\n");
        await using var console = Create();

        await console.WaitForAsync("ready");
        var second = await console.WaitForAsync(new Regex("ready #(\\d)\n"));
        Assert.AreEqual("2", second.Groups[1].Value);

        var third = console.WaitForAsync("ready");
        await Task.Delay(100);
        Assert.IsFalse(third.IsCompleted);
        Write("rea");
        await Task.Delay(100);
        Write("dy #3");
        await third;
        Assert.AreEqual("start\nready #1\nready #2\nready #3", console.Text);
    }

    [TestMethod]
    public async Task WaitFor_TimeoutShowsTheLastLines()
    {
        Write(string.Concat(Enumerable.Range(1, 100).Select(static line => $"line {line}\r\n")));
        await using var console = Create();

        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => console.WaitForAsync("never", TimeSpan.FromMilliseconds(50)));

        Assert.Contains("'never'", failure.Message);
        Assert.Contains($"line 41{Environment.NewLine}", failure.Message);
        Assert.Contains($"line 100{Environment.NewLine}", failure.Message);
        Assert.DoesNotContain($"line 40{Environment.NewLine}", failure.Message);
    }

    [TestMethod]
    public async Task WaitFor_EndOfQemuFailsAtOnceUnlessTheTextIsThere()
    {
        Write("last words");
        await using var console = Create(whyEnded: static () => "QEMU has ended.");

        await console.WaitForAsync("last words");
        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => console.WaitForAsync("more"));

        Assert.Contains("QEMU has ended.", failure.Message);
        Assert.Contains("last words", failure.Message);
    }

    [TestMethod]
    public async Task WaitFor_PanicBeforeTheTextFailsUnlessExpected()
    {
        Write("ready\r\nKernel panic - not syncing\r\nready\r\n");
        await using var console = Create();
        await console.WaitForAsync("ready");
        var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(() => console.WaitForAsync("ready"));
        Assert.Contains("The kernel panicked", failure.Message);

        await using var tolerant = Create(expectPanic: true);
        await tolerant.WaitForAsync("ready");
        await tolerant.WaitForAsync("ready");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Run_TimeoutIncludesConnectingAndWritingInput(bool stallWrite)
    {
        Write("melody-recovery> ");
        using var lifetime = new CancellationTokenSource();
        await using var console = new VmConsole(_logPath, new VmConsole.Settings
        {
            WhyEnded = static () => null,
            ConnectInputAsync = async token =>
            {
                if (!stallWrite) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new StalledInput();
            },
            CancellationToken = lifetime.Token,
        });
        await console.WaitForAsync("melody-recovery> ");

        try
        {
            var failure = await Assert.ThrowsExactlyAsync<AssertFailedException>(
                () => console.RunAsync("status", TimeSpan.FromMilliseconds(50)).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Contains("status", failure.Message);
            Assert.Contains("melody-recovery>", failure.Message);
        }
        finally
        {
            await lifetime.CancelAsync();
        }
    }

    [TestMethod]
    public async Task Run_TypesTheCommandAndReturnsItsOutput()
    {
        Write("melody-recovery> ");
        var typed = new MemoryStream();
        await using var console = Create(input: typed);
        await console.WaitForAsync("melody-recovery> ");

        Write("status\r\nGeneration: a\r\nHealthy\r\nmelody-recovery> ");
        Assert.AreEqual("Generation: a\nHealthy\n", await console.RunAsync("status"));

        Assert.AreEqual("status\n", Encoding.UTF8.GetString(typed.ToArray()));
    }

    private VmConsole Create(Func<string?>? whyEnded = null, bool expectPanic = false, Stream? input = null) => new(_logPath, new VmConsole.Settings
    {
        WhyEnded = whyEnded ?? (static () => null),
        ConnectInputAsync = _ => Task.FromResult(input ?? Stream.Null),
        ExpectPanic = expectPanic,
    });

    private sealed class StalledInput : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
    }

    // As QEMU does: the file stays open and grows.
    private void Write(string text)
    {
        using var file = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        file.Write(Encoding.UTF8.GetBytes(text));
    }
}
