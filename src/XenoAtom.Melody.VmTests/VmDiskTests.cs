// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.VmTests;

/// <summary>What finds a text on a disk. When it misses a copy, a test says that a password is nowhere although it is there.</summary>
[TestClass]
public sealed class VmDiskTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(0)]
    [DataRow(3)]
    public async Task Find_SeesEachCopy_WhereverAPartEnds(int contextLength)
    {
        byte[] content = Encoding.ASCII.GetBytes("key..key-keykey-__ke_key.ke");
        string[] expected = contextLength == 0 ? ["", "", "", "", ""] : ["", "y..", "ey-", "key", "ke_"];
        for (int partLength = contextLength + 4; partLength <= content.Length + 1; partLength++)
        {
            using var stream = new MemoryStream(content);
            string[] found = await VmDisk.FindAsync(stream, "key", contextLength, partLength, TestContext.CancellationToken);
            CollectionAssert.AreEqual(expected, found, $"{partLength}: {string.Join('|', found)}");
        }
    }

    [TestMethod]
    public async Task Find_GivesNothing_WithoutACopy()
    {
        foreach (string content in (string[])["", "k", "ke", "kekekeke", "yek.kye"])
        {
            using var stream = new MemoryStream(Encoding.ASCII.GetBytes(content));
            Assert.IsEmpty(await VmDisk.FindAsync(stream, "key", contextLength: 2, partLength: 6, TestContext.CancellationToken), content);
        }
    }
}
