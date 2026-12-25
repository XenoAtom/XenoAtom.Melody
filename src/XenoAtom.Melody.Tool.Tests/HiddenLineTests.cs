// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>The keys of a line that the terminal does not show. That it does not show them needs a real terminal, which the tests with a virtual machine have.</summary>
[TestClass]
public sealed class HiddenLineTests
{
    private const string Backspace = "\b", Clear = "\u0015";

    [TestMethod]
    [DataRow("secret", "secret")]
    [DataRow(" é =\"\\ ", " é =\"\\ ", DisplayName = "Each character counts")]
    [DataRow("", "")]
    [DataRow("secrt" + Backspace + "et", "secret")]
    [DataRow(Backspace + "a" + Backspace + Backspace + "b", "b")]
    [DataRow("a🔑" + Backspace + "b", "ab", DisplayName = "A character of two chars")]
    [DataRow("wrong" + Clear + "secret", "secret")]
    [DataRow("se\tcr\u001be\0t", "secret", DisplayName = "Other keys")]
    public void ReadsUntilTheEnterKey(string keys, string expected)
    {
        var next = new Queue<ConsoleKeyInfo>([.. keys.Select(CreateKey), CreateKey('\r'), CreateKey('x')]);
        Assert.AreEqual(expected, HiddenLine.Read(next.Dequeue));
        Assert.HasCount(1, next);
    }

    private static ConsoleKeyInfo CreateKey(char character) => new(character, character switch { '\r' => ConsoleKey.Enter, '\b' => ConsoleKey.Backspace, _ => ConsoleKey.None }, shift: false, alt: false, control: character == '\u0015');
}
