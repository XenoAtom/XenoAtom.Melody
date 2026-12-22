// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The limit of the build of an image, without a build.
/// </summary>
[TestClass]
public sealed class VmImageTests
{
    [TestMethod]
    public async Task Build_ThatHangsSaysWhatWasRunning()
    {
        var failure = await Assert.ThrowsExactlyAsync<TimeoutException>(() => VmImage.BuildWithTimeoutAsync("default", TimeSpan.FromMilliseconds(50), HangAsync));

        Assert.Contains("'default'", failure.Message);
        Assert.Contains("Command 'dotnet publish'", failure.Message);
    }

    [TestMethod]
    public async Task Build_OfACanceledTestIsCanceled()
    {
        using var test = new CancellationTokenSource();
        var build = VmImage.BuildWithTimeoutAsync("default", TimeSpan.FromMinutes(1), HangAsync, test.Token);
        await test.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => build);
    }

    private static async Task<VmImage> HangAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
        catch (OperationCanceledException exception)
        {
            throw new OperationCanceledException("Command 'dotnet publish' was canceled.", exception, cancellationToken);
        }

        throw new InvalidOperationException();
    }
}
