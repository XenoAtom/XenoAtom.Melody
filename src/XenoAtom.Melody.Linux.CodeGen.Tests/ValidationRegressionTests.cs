using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class ValidationRegressionTests
{
    private static JsonNode ReadSpec() => JsonNode.Parse(File.ReadAllText(
        Path.Combine(RepositoryPaths.GetSpecsDirectory(), UapiSpecLoader.DefaultSpecFileName)))!;

    [TestMethod]
    [DataRow("openFlags")]
    [DataRow("ioctls")]
    [DataRow("structs")]
    public void Spec_RejectsMissingOrNullCollections(string property)
    {
        var json = ReadSpec();
        json[property] = null;
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()));
        json.AsObject().Remove(property);
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()));
    }

    [TestMethod]
    [DataRow("/tmp/syscall.tbl")]
    [DataRow("C:\\tables\\syscall.tbl")]
    [DataRow("C:syscall.tbl")]
    [DataRow("\\\\server\\share\\syscall.tbl")]
    [DataRow("../syscall.tbl")]
    [DataRow("child/syscall.tbl")]
    [DataRow("child\\syscall.tbl")]
    public void Spec_RejectsNonLocalTableNames(string path)
    {
        var json = ReadSpec();
        json["architectures"]!["x86_64"]!["syscallTable"] = path;
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()));
    }

    [TestMethod]
    [DataRow("null-arch")]
    [DataRow("extra-arch")]
    [DataRow("bad-abi")]
    [DataRow("duplicate-abi")]
    [DataRow("wrong-abi")]
    [DataRow("wrong-class")]
    [DataRow("keyword")]
    [DataRow("enum-name")]
    [DataRow("class-name")]
    [DataRow("reserved-enum-field")]
    [DataRow("unknown-syscall-arch")]
    [DataRow("missing-number")]
    [DataRow("null-field-offsets")]
    [DataRow("invalid-field-name")]
    [DataRow("invalid-offset")]
    [DataRow("invalid-size")]
    [DataRow("wrong-arch-specific")]
    [DataRow("wrong-payload-size")]
    [DataRow("multiline-version")]
    public void Spec_RejectsInvalidMetadata(string mutation)
    {
        var json = ReadSpec();
        var arch = json["architectures"]!["x86_64"]!;
        var layout = json["structs"]![0]!["x86_64"]!;
        switch (mutation)
        {
            case "null-arch": json["architectures"]!["x86_64"] = null; break;
            case "extra-arch": json["architectures"]!["other"] = arch.DeepClone(); break;
            case "bad-abi": arch["abis"]![0] = "bad abi"; break;
            case "duplicate-abi": arch["abis"]!.AsArray().Add("common"); break;
            case "wrong-abi": arch["abis"]![1] = "x32"; break;
            case "wrong-class": arch["csharpClassName"] = "Other"; break;
            case "keyword": json["syscalls"]![0]!["csharpName"] = "class"; break;
            case "enum-name": json["syscalls"]![0]!["csharpName"] = "LinuxSyscallId"; break;
            case "class-name": json["syscalls"]![0]!["csharpName"] = "X64"; break;
            case "reserved-enum-field": json["syscalls"]![0]!["csharpName"] = "value__"; break;
            case "unknown-syscall-arch": json["syscalls"]![0]!["architecture"] = "riscv64"; break;
            case "missing-number": json["ioctls"]![0]!.AsObject().Remove("number"); break;
            case "null-field-offsets": layout["fieldOffsets"] = null; break;
            case "invalid-field-name": layout["fieldOffsets"]!["bad field"] = 0; break;
            case "invalid-offset": layout["fieldOffsets"]!["flags"] = 24; break;
            case "invalid-size": layout["size"] = 25; break;
            case "wrong-arch-specific": json["openFlags"]![0]!["archSpecific"] = true; break;
            case "wrong-payload-size":
                json["ioctls"]![0]!["payloadSize"] = 4;
                json["ioctls"]![0]!["encoded"] = UapiSpecLoader.ComputeIoc("Write", (byte)'b', 0, 4);
                break;
            case "multiline-version": json["provenance"]!["kernelVersion"] = "6.12\nextra"; break;
        }
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()), mutation);
    }

    [TestMethod]
    [DataRow("\"schemaVersion\": 1", "\"schemaVersion\": 2, \"schemaVersion\": 1")]
    [DataRow("\"flags\": 0", "\"flags\": 8, \"flags\": 0")]
    public void Spec_RejectsDuplicateJsonProperties(string before, string after)
    {
        string json = File.ReadAllText(Path.Combine(RepositoryPaths.GetSpecsDirectory(), UapiSpecLoader.DefaultSpecFileName));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            UapiSpecLoader.ParseSpec(json.Replace(before, after, StringComparison.Ordinal)));
    }

    [TestMethod]
    public void Parser_RejectsDuplicateNamesEvenInExcludedAbis()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SyscallTableParser.Parse(
            "512 x32 read sys_read\n513 x32 read sys_read", "x86_64", SyscallTableParser.X86_64Abis));
    }

    [TestMethod]
    [DataRow("2147483648 common read sys_read")]
    [DataRow("+1 common read sys_read")]
    [DataRow("1 common read invalid-symbol")]
    [DataRow("1 common read sys_read invalid-symbol")]
    public void Parser_RejectsMalformedRows(string text) =>
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SyscallTableParser.Parse(text, "x86_64", SyscallTableParser.X86_64Abis));

    [TestMethod]
    public void Parser_RejectsInvalidAbiSelection() =>
        Assert.ThrowsExactly<ArgumentException>(() =>
            SyscallTableParser.Parse("0 common read sys_read", "x86_64", ["bad abi"]));

    [TestMethod]
    [DataRow("Equals")]
    [DataRow("GetType")]
    [DataRow("GetHashCode")]
    [DataRow("ToString")]
    [DataRow("ReferenceEquals")]
    [DataRow("MemberwiseClone")]
    public void Spec_RejectsNamesThatProduceCompilerHidingWarnings(string name)
    {
        var json = ReadSpec();
        json["syscalls"]![0]!["csharpName"] = name;
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()));
    }

    [TestMethod]
    public void Spec_RejectsUnknownProperties()
    {
        var json = ReadSpec();
        json["syscalls"]![0]!["cshaprName"] = "Read";
        Assert.ThrowsExactly<InvalidDataException>(() => UapiSpecLoader.ParseSpec(json.ToJsonString()));
    }

    [TestMethod]
    public void DeterministicWriter_NormalizesAndHashesTheActualBytes()
    {
        var bundle = UapiSpecLoader.LoadBundle(RepositoryPaths.GetSpecsDirectory());
        string path = Path.Combine(Path.GetTempPath(), $"codegen-{Guid.NewGuid():N}.txt");
        try
        {
            const string text = "one\r\ntwo\rthree";
            MergedSyscallExporter.WriteDeterministicUtf8(path, text);
            CollectionAssert.AreEqual(Encoding.UTF8.GetBytes("one\ntwo\nthree\n"), File.ReadAllBytes(path));
            var summary = MergedSyscallExporter.BuildSummary(bundle, new Dictionary<string, string> { ["sample"] = text });
            Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))), summary.GeneratedFilesSha256["sample"]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
