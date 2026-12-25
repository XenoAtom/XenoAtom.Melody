// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests;

/// <summary>The file with what a machine has set, which people read and write too.</summary>
[TestClass]
public sealed class SettingsFileTests
{
    private const string Shape = """The file needs "format": 1 and "groups", which has an object for each group, and nothing else.""";

    [TestMethod]
    public void AFile_KeepsExactlyWhatIsSaved()
    {
        const string values = """{"label1":"a","label":"b","cards":{"x":null},"text":"M\u00fcnchen \u003cb\u003e"}""";
        var groups = new Dictionary<string, JsonObject> { ["sample.clock"] = JsonNode.Parse(values)!.AsObject(), ["sample.none"] = [] };
        string text = Encoding.UTF8.GetString(SettingsFile.Write(groups, isReadable: true));
        Assert.AreEqual("""
            {
              "format": 1,
              "groups": {
                "sample.clock": {
                  "label1": "a",
                  "label": "b",
                  "cards": {
                    "x": null
                  },
                  "text": "München <b>"
                },
                "sample.none": {}
              }
            }
            """.ReplaceLineEndings("\n"), text);
        Assert.DoesNotContain("\n", Encoding.UTF8.GetString(SettingsFile.Write(groups)));
        foreach (byte[] file in (byte[][])[SettingsFile.Write(groups), Encoding.UTF8.GetBytes(text), [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n"))]])
        {
            Dictionary<string, JsonObject> read = SettingsFile.Read(file);
            Assert.AreSequenceEqual(["sample.clock", "sample.none"], read.Keys);
            Assert.IsTrue(JsonNode.DeepEquals(groups["sample.clock"], read["sample.clock"]));
            Assert.AreEqual("label1 label cards text", string.Join(' ', read["sample.clock"].Select(static item => item.Key)));
        }
    }

    /// <summary>Its message can reach a log, so it has nothing of the content.</summary>
    [TestMethod]
    [DataRow("", "The file is not valid JSON. The first mistake is in line 1.")]
    [DataRow("{\n\"format\": 1,\n\"groups\": { \"a.b\": { \"secret\": \"x\" \"y\" } } }", "The file is not valid JSON. The first mistake is in line 3.")]
    [DataRow("""{"format":1,"groups":{},}""", "The file is not valid JSON. The first mistake is in line 1.")]
    [DataRow("""{"format":2,"groups":{"a.b":{}},"more":1}""", "The file has the format 2, and this version of Melody only knows 1.")]
    [DataRow("""{"format":1e99,"groups":{}}""", "The file has the format 1e99, and this version of Melody only knows 1.")]
    [DataRow("""{"format":"secret","groups":{}}""", Shape)]
    [DataRow("""{"groups":{}}""", Shape)]
    [DataRow("""{"format":1}""", Shape)]
    [DataRow("""{"format":1,"groups":null}""", Shape)]
    [DataRow("""{"format":1,"groups":{"secret":null}}""", Shape)]
    [DataRow("""{"format":1,"groups":{"":{}}}""", Shape)]
    [DataRow("""{"format":1,"groups":{"../x":{}}}""", Shape)]
    [DataRow("""{"format":1,"groups":{"a.b":{"\ud800":1}}}""", Shape)]
    [DataRow("""{"format":1,"groups":{"a.b":["secret"]}}""", Shape)]
    [DataRow("""{"format":1,"groups":{},"secret":1}""", Shape)]
    [DataRow("""{"format":1,"groups":{"a.b":{"secret":"\ud800"}}}""", Shape)]
    [DataRow("""[]""", Shape)]
    [DataRow("""null""", Shape)]
    public void SomethingElse_IsRefused(string content, string message) =>
        Assert.AreEqual(message, Assert.ThrowsExactly<InvalidDataException>(() => SettingsFile.Read(Encoding.UTF8.GetBytes(content))).Message);

    [TestMethod]
    public void TheReaderRejectsOtherEncodingsAndExcessiveDepth()
    {
        const string json = """{"format":1,"groups":{"a.b":{"text":"x"}}}""";
        byte[] invalid = Encoding.UTF8.GetBytes(json);
        invalid[json.LastIndexOf('x')] = 0xff;
        byte[] deep = Encoding.UTF8.GetBytes(json.Replace("\"x\"", new string('[', 65) + "0" + new string(']', 65)));
        foreach (byte[] bytes in (byte[][])[invalid, Encoding.Unicode.GetBytes(json), Encoding.BigEndianUnicode.GetBytes(json), deep])
            Assert.ThrowsExactly<InvalidDataException>(() => SettingsFile.Read(bytes));
    }

    [TestMethod]
    [DataRow("""{"format":1,"groups":{"a.b":{"x":1,"x":2}}}""")]
    [DataRow("""{"format":1,"groups":{"a.b":{"x":{"ab":1,"a\u0062":2}}}}""")]
    [DataRow("""{"format":1,"groups":{"a.b":{},"a.b":{}}}""")]
    public void ANameThatIsThereTwice_IsRefused(string content) =>
        Assert.AreEqual("The file has a name twice in the same object.", Assert.ThrowsExactly<InvalidDataException>(() => SettingsFile.Read(Encoding.UTF8.GetBytes(content))).Message);
}
