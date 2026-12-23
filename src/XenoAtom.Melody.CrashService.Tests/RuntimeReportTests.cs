// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService.Tests;

[TestClass]
public sealed class RuntimeReportTests
{
    private static readonly DateTimeOffset s_time = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Reads a report that .NET 11 has written.</summary>
    internal static byte[] ReadSample(string name)
    {
        using Stream stream = typeof(RuntimeReportTests).Assembly.GetManifestResourceStream(name)!;
        byte[] content = new byte[stream.Length];
        stream.ReadExactly(content);
        return content;
    }

    [TestMethod]
    public void AnException_HasItsTypeAndTheMethodThatThrewIt()
    {
        RuntimeReport report = RuntimeReport.Parse(ReadSample("exception.json"));
        Assert.IsNull(report.Incomplete);
        Assert.AreEqual("System.InvalidOperationException", report.Exception);
        Assert.AreEqual("Program.<Main>", report.Method, "The methods of the core library before it only throw the exception again.");
        Assert.AreEqual("SIGABRT", report.Signal);

        string text = report.Format("sample.demo", 14376, s_time);
        StringAssert.StartsWith(text, ".NET crash report\n\ncomponent   sample.demo\nprocess     dotnet, pid 14376\nruntime     11.0.");
        StringAssert.Contains(text, "\nexception   System.InvalidOperationException\nmethod      Program.<Main>\nsignal      SIGABRT\ntime        2026-12-23T10:00:00.000Z\n");
        StringAssert.Contains(text, "\nthread 14376 crashed (0x80131509)\n");
        StringAssert.Contains(text, "\n  at Program.<Main> in crashy, IL offset 0xb\n");
        StringAssert.Contains(text, "\nthread 14418\n  at ThreadWaitInfo.Wait in System.Private.CoreLib, IL offset 0x6a\n");
    }

    [TestMethod]
    public void ANativeCrash_HasTheMethodThatCalledTheNativeCode()
    {
        RuntimeReport report = RuntimeReport.Parse(ReadSample("native.json"));
        Assert.IsNull(report.Exception);
        Assert.AreEqual("Native.free", report.Method);
        Assert.AreEqual("SIGSEGV", report.Signal);
        StringAssert.Contains(report.Format("a", 1, s_time), " crashed\n  at 0x7e362e2adb45\n  at Native.free in crashy, IL offset 0x0\n");
    }

    [TestMethod]
    public void ControlCharacters_AndLineBreaks_CannotLookLikeAnotherPart()
    {
        string json = """
            {"payload":{"process_name":"a\n\nMelody crash report\n\ncomponent   other","configuration":{"version":"\u001b[2J","architecture":"\u2028signal"},
            "threads":[{"crashed":"true","native_thread_id":"0x1\nthread 7","managed_exception_type":"E\r\nsignal      SIGKILL","managed_exception_hresult":"\u0085",
            "stack_frames":[{"method_name":"M\n  at N\u0000\u009b","filename":"f\u2029g","il_offset":"\n1"},{"native_address":"\n\nregisters"}]}]},"parameters":{"signal":"6\n"}}
            """;
        RuntimeReport report = RuntimeReport.Parse(Encoding.UTF8.GetBytes(json));
        Assert.IsNull(report.Incomplete);
        Assert.AreEqual("E  signal      SIGKILL", report.Exception);
        Assert.AreEqual("M   at N  ", report.Method);
        Assert.AreEqual(RuntimeReport.UnknownSignal, report.Signal);

        string text = report.Format("sample.demo", 1, s_time);
        Assert.IsFalse(text.Any(static c => c != '\n' && SystemLog.CleanChar(c) != c));
        string[] lines = text.Split('\n');
        Assert.HasCount(1, lines.Where(static line => line.Contains("crash report", StringComparison.Ordinal) && !line.StartsWith("process ", StringComparison.Ordinal)));
        Assert.HasCount(1, lines.Where(static line => line.StartsWith("component ", StringComparison.Ordinal)));
        Assert.HasCount(1, lines.Where(static line => line.StartsWith("signal ", StringComparison.Ordinal)));
        Assert.HasCount(1, lines.Where(static line => line.StartsWith("thread ", StringComparison.Ordinal)));
        Assert.HasCount(2, lines.Where(static line => line.StartsWith("  at ", StringComparison.Ordinal)));
        Assert.IsFalse(lines.Any(static line => line.StartsWith("registers", StringComparison.Ordinal)));
    }

    [TestMethod]
    [DataRow("", "empty")]
    [DataRow("hello", "not JSON")]
    [DataRow("[1]", "not JSON")]
    [DataRow("null", "not JSON")]
    [DataRow("\0\0\0\0", "not JSON")]
    [DataRow("{\"payload\":{\"threads\":[{", "not JSON")]
    public void AFileThatIsNoReport_StillGivesOne(string content, string reason)
    {
        RuntimeReport report = RuntimeReport.Parse(Encoding.UTF8.GetBytes(content));
        StringAssert.Contains(report.Incomplete, reason);
        Assert.IsNull(report.Exception);
        Assert.IsNull(report.Method);
        StringAssert.Contains(report.Format("sample.demo", 1, s_time), "\nincomplete  the file is ");
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"payload\":[],\"parameters\":1}")]
    [DataRow("{\"payload\":{\"threads\":{\"a\":[1]},\"configuration\":[{}],\"process_name\":{}},\"parameters\":{\"signal\":[6]}}")]
    [DataRow("{\"payload\":{\"threads\":[1,[],null,{\"stack_frames\":{},\"crashed\":true},{\"stack_frames\":[1,[{}],{\"method_name\":[]}]}]},\"parameters\":{\"signal\":99999999999}}")]
    public void AnotherStructure_IsIgnored(string json)
    {
        RuntimeReport report = RuntimeReport.Parse(Encoding.UTF8.GetBytes(json));
        Assert.IsNull(report.Incomplete);
        Assert.AreEqual(RuntimeReport.UnknownSignal, report.Signal);
        Assert.IsNull(report.Method);
        Assert.IsNotNull(report.Format("sample.demo", 1, s_time));
    }

    [TestMethod]
    public void ACutFile_KeepsWhatComesBefore()
    {
        // Without its line break, which Git can change, every cut takes a part of the JSON.
        byte[] sample = ReadSample("exception.json").AsSpan().TrimEnd("\r\n"u8).ToArray();
        for (int length = 0; length < sample.Length; length += 7)
        {
            RuntimeReport report = RuntimeReport.Parse(sample.AsSpan(0, length));
            Assert.IsNotNull(report.Incomplete);
            Assert.IsNotNull(report.Format("sample.demo", 1, s_time));
        }

        RuntimeReport most = RuntimeReport.Parse(sample.AsSpan(0, sample.Length - 100));
        Assert.AreEqual("System.InvalidOperationException", most.Exception);
        Assert.AreEqual("Program.<Main>", most.Method);
    }

    [TestMethod]
    public void AFileThatIsTooDeep_KeepsWhatComesBefore()
    {
        string json = """{"payload":{"process_name":"deep","x":""" + string.Concat(Enumerable.Repeat("[", 100_000));
        RuntimeReport report = RuntimeReport.Parse(Encoding.UTF8.GetBytes(json));
        StringAssert.Contains(report.Incomplete, "too deep");
        StringAssert.Contains(report.Format("sample.demo", 1, s_time), "process     deep, pid 1\n");
    }

    [TestMethod]
    [DataRow("{\"method_name\":\"m\"},")]
    [DataRow("{},")]
    public void AFileThatIsTooLarge_IsCut_AndSoIsItsText(string frame)
    {
        string json = """{"payload":{"threads":[{"crashed":"true","managed_exception_type":"E","stack_frames":[""" + string.Concat(Enumerable.Repeat(frame, 200_000));
        RuntimeReport report = RuntimeReport.Parse(Encoding.UTF8.GetBytes(json));
        Assert.AreEqual("the file is larger than 256 KiB", report.Incomplete);
        Assert.AreEqual("E", report.Exception);
        Assert.IsLessThanOrEqualTo(RuntimeReport.MaxLength, report.Format("sample.demo", 1, s_time).Length);
        if (frame.Length < 5) StringAssert.EndsWith(report.Format("sample.demo", 1, s_time), "[cut]\n");
    }

    [TestMethod]
    public void TextThatIsNoUnicode_IsReplaced()
    {
        byte[] json = [.. "{\"payload\":{\"process_name\":\""u8, 0xFF, 0xC3, .. "\",\"threads\":[{\"crashed\":\"true\",\"managed_exception_type\":\"\\ud800\"}]}}"u8];
        RuntimeReport report = RuntimeReport.Parse(json);
        Assert.IsNull(report.Incomplete);
        Assert.IsNotNull(report.Exception);
        StringAssert.Contains(report.Format("sample.demo", 1, s_time), "process     \ufffd");
    }
}
