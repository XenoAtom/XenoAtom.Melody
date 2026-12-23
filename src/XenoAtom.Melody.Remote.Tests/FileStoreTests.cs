// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The files that a PC has sent.</summary>
[TestClass]
public sealed class FileStoreTests
{
    private readonly string _folder = Directory.CreateTempSubdirectory("melody-files-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero));
    private long _diskLength = 1000;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task AFile_IsThereCompletely_OrNotAtAll()
    {
        FileStore store = Create();
        byte[] content = "some content"u8.ToArray();
        string hash = GetHash(content);

        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.StoreAsync(hash, new MemoryStream("some contend"u8.ToArray()), content.Length, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => store.StoreAsync(hash, new MemoryStream([.. content, 1]), content.Length, CancellationToken.None));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.StoreAsync(hash, new MemoryStream(content), content.Length, new CancellationToken(canceled: true)));
        Assert.AreSequenceEqual([hash], store.GetMissing([hash, hash]));
        Assert.IsEmpty(GetFiles());

        await store.StoreAsync(hash, new MemoryStream(content), content.Length, CancellationToken.None);
        await store.StoreAsync(hash, new MemoryStream(content), content.Length, CancellationToken.None);
        Assert.IsEmpty(store.GetMissing([hash]));
        Assert.AreSequenceEqual([$"files/{hash}"], GetFiles());

        // A process that has ended in the middle leaves a part.
        File.WriteAllText(Path.Combine(_folder, "incoming", "part"), "some");
        Assert.IsEmpty(Create().GetMissing([hash]));
        Assert.AreSequenceEqual([$"files/{hash}"], GetFiles());
    }

    [TestMethod]
    public async Task AFullStore_ForgetsWhatNobodyHasUsedForTheLongestTime()
    {
        // Half of the disk is for files: five of 100 bytes.
        FileStore store = Create();
        for (int i = 0; i < 5; i++)
        {
            await StoreAsync(store, i);
            _time.Advance(TimeSpan.FromMinutes(1));
        }
        await Assert.ThrowsExactlyAsync<IOException>(() => StoreAsync(store, 5));

        _time.Advance(FileStore.KeepTime);
        Assert.IsEmpty(store.GetMissing([GetHash(0)])); // This is a use.
        await StoreAsync(store, 5);
        AssertStored(0, 2, 3, 4, 5);

        // The next process knows the order, and what was used a moment ago.
        store = Create();
        await StoreAsync(store, 6);
        await StoreAsync(store, 7);
        await StoreAsync(store, 8);
        AssertStored(0, 5, 6, 7, 8);
        await Assert.ThrowsExactlyAsync<IOException>(() => StoreAsync(store, 9));
    }

    [TestMethod]
    public async Task FilesThatArriveAtTheSameTime_CountTogether()
    {
        FileStore store = Create();
        var first = new SlowStream(GetContent(0));
        Task storing = store.StoreAsync(GetHash(0), first, 400, CancellationToken.None); // Announced more than it has.
        await Assert.ThrowsExactlyAsync<IOException>(() => store.StoreAsync(GetHash(1), new MemoryStream(GetContent(1)), 200, CancellationToken.None));
        await StoreAsync(store, 2);
        first.Continue.SetResult();
        await storing;
        await StoreAsync(store, 3);
        Assert.AreEqual(3, GetFiles().Length);
    }

    [TestMethod]
    public void OnlyAHash_IsTheNameOfAFile()
    {
        FileStore store = Create();
        foreach (string name in (string[])["", "../../etc/passwd", new string('A', 64), new string('0', 63)])
        {
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Assert.ThrowsExactly<JsonRpcException>(() => store.GetMissing([name])).Code);
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, Assert.ThrowsExactly<JsonRpcException>(() => store.Open(name)).Code);
        }
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, Assert.ThrowsExactly<JsonRpcException>(() => store.Open(GetHash(0))).Code);
    }

    private static byte[] GetContent(int number) => Encoding.ASCII.GetBytes($"{number,100}");

    private static string GetHash(int number) => GetHash(GetContent(number));

    private static string GetHash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private async Task StoreAsync(FileStore store, int number)
    {
        await store.StoreAsync(GetHash(number), new MemoryStream(GetContent(number)), 100, CancellationToken.None);
        File.SetLastWriteTimeUtc(Path.Combine(_folder, "files", GetHash(number)), _time.GetUtcNow().UtcDateTime); // The disk does not have the clock of the test.
    }

    private void AssertStored(params int[] numbers) => Assert.AreSequenceEqual(numbers.Select(static number => $"files/{GetHash(number)}").Order(), GetFiles().Order());

    private FileStore Create() => new(_folder, _time, getFreeSpace: () => _diskLength - Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Sum(static path => new FileInfo(path).Length));

    private string[] GetFiles() => [.. Directory.EnumerateFiles(_folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(_folder, path).Replace('\\', '/'))];

    private sealed class SlowStream(byte[] content) : MemoryStream(content)
    {
        internal TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Continue.Task;
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }
}
