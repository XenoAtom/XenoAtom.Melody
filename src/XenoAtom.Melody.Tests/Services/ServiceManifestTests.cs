// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class ServiceManifestTests
{
    private const string Small = """
        {
          "format": 1,
          "id": "sample.clock",
          "version": "1.0.0",
          "entry": "Clock.Service.dll",
          "start": "demand"
        }

        """;

    private const string Large = """
        {
          "format": 1,
          "id": "sample.clock",
          "version": "1.2.0-beta.1",
          "entry": "Clock.Service.dll",
          "start": "boot",
          "provides": [
            {
              "contract": "sample.clock",
              "version": "2.3",
              "hash": "sha256:6b1f",
              "permissions": {
                "read": "sensitive",
                "set": "restricted"
              }
            }
          ],
          "use": {
            "contracts": [
              {
                "contract": "sample.network",
                "version": "1.0",
                "optional": true,
                "permissions": [
                  "ask-time"
                ]
              }
            ],
            "devices": [
              {
                "class": "input",
                "readWrite": true
              }
            ],
            "kernel": [
              "read-kernel-log",
              "set-time",
              "manage-network"
            ],
            "programs": [
              "mkfs.fat"
            ],
            "network": {
              "listen": [
                443
              ]
            },
            "state": true
          },
          "waitFor": [
            "network.online"
          ],
          "sets": [
            "clock.synchronized"
          ],
          "limits": {
            "memoryMiB": 64,
            "processes": 16,
            "cpuPercent": 150,
            "openFiles": 100
          }
        }

        """;

    /// <summary>An app has the same file, with one line more.</summary>
    private const string App = """
        {
          "format": 1,
          "kind": "app",
          "id": "sample.hello",
          "version": "1.0.0",
          "entry": "Hello.dll",
          "start": "boot"
        }

        """;

    private const string WithSettings = """
        {
          "format": 2,
          "id": "sample.clock",
          "version": "1.0.0",
          "entry": "Clock.Service.dll",
          "start": "demand",
          "settings": {
            "sample.clock": {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "title": "sample.clock",
              "x-jsonrpc-schema": true,
              "description": "How the clock looks.",
              "type": "object",
              "properties": {
                "servers": {
                  "description": "The time servers.",
                  "type": "array",
                  "items": {
                    "type": "string",
                    "x-format": "HostAndPort"
                  },
                  "default": []
                }
              },
              "additionalProperties": false,
              "x-risk": "None"
            },
            "sample.clock.night": {
              "$schema": "http://json-schema.org/draft-07/schema#",
              "title": "sample.clock.night",
              "x-jsonrpc-schema": true,
              "description": "What it does at night.",
              "type": "object",
              "properties": {},
              "additionalProperties": false
            }
          }
        }

        """;

    [TestMethod]
    [DataRow(Small)]
    [DataRow(Large)]
    [DataRow(App)]
    [DataRow(WithSettings)]
    public void File_IsWrittenAsItWasRead(string json)
    {
        json = json.ReplaceLineEndings("\n");
        Assert.AreEqual(json, Parse(json).ToJson());
    }

    [TestMethod]
    public void File_HasTheValues()
    {
        ServiceManifest manifest = Parse(Large);
        Assert.AreEqual(ServiceStart.Boot, manifest.Start);
        Assert.AreEqual(new ContractVersion(2, 3), manifest.Provides[0].Version);
        Assert.AreEqual(PermissionLevel.Restricted, manifest.Provides[0].Permissions["set"]);
        Assert.IsTrue(manifest.Use.Contracts[0].IsOptional);
        CollectionAssert.AreEqual(new[] { KernelRight.ReadKernelLog, KernelRight.SetTime, KernelRight.ManageNetwork }, manifest.Use.Kernel);
        CollectionAssert.AreEqual(new[] { "mkfs.fat" }, manifest.Use.Programs);
        CollectionAssert.AreEqual(new[] { 443 }, manifest.Use.Network!.Listen);
        Assert.AreEqual(64, manifest.Limits.MemoryMiB);
        Assert.IsNull(Parse(Small).Use.Network);
        Assert.IsEmpty(Parse(Small).Provides);
        Assert.AreEqual(ServiceKind.Service, manifest.Kind);
        Assert.AreEqual(ServiceKind.App, Parse(App).Kind);
    }

    [TestMethod]
    public void Settings_AreReadWithTheirSchemas()
    {
        SettingsSchema[] settings = Parse(WithSettings).ReadSettings();
        CollectionAssert.AreEqual(new[] { "sample.clock", "sample.clock.night" }, settings.Select(static group => group.Name).ToArray());
        Assert.AreEqual(TextFormat.HostAndPort, settings[0].Root.Find("servers")!.Type.Element!.Format);
        Assert.IsEmpty(Parse(Small).ReadSettings());
    }

    [TestMethod]
    [DataRow("\"format\": 2", "\"format\": 1", "service.json has settings, which need the format 2, and it has the format 1.", DisplayName = "An earlier format")]
    [DataRow("\"format\": 2,", "\"format\": 2, \"kind\": \"app\",", "An app has no settings.", DisplayName = "An app")]
    [DataRow("\"sample.clock.night\": {", "\"sample.night\": {", "'sample.night' cannot be a group of settings of the service 'sample.clock'. A group has the id of its service", DisplayName = "The group of another service")]
    [DataRow("\"sample.clock.night\": {", "\"sample.clock.main\": {", "'sample.clock.main' cannot be a group of settings", DisplayName = "The reserved word")]
    [DataRow("\"sample.clock.night\": {", "\"sample.clock.day\": {", "The settings 'sample.clock.day' have a schema that cannot be used: it is the schema of 'sample.clock.night'.", DisplayName = "The schema of another group")]
    [DataRow("\"x-risk\": \"None\"", "\"x-risk\": \"WeakensSecurity\"", "The settings 'sample.clock' have a schema that cannot be used: the group has the risk WeakensSecurity, which this version of Melody does not support yet.", DisplayName = "A newer feature")]
    [DataRow("\"The time servers.\"", "\"\"", "The settings 'sample.clock' have a schema that cannot be used: 'servers' has no description.", DisplayName = "No description")]
    [DataRow("\"properties\": {},", "", "The settings 'sample.clock.night' have a schema that cannot be used: the group has no 'properties'.", DisplayName = "No members")]
    public void WrongSettings_AreRefusedWithTheReason(string text, string replacement, string message)
    {
        Assert.Contains(text, WithSettings);
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Parse(WithSettings.Replace(text, replacement)));
        StringAssert.Contains(exception.Message, message);
    }

    [TestMethod]
    [DataRow("\"settings\": {", "\"settings\": {}, \"settings\": {", DisplayName = "The settings twice")]
    [DataRow("\"sample.clock.night\": {", "\"sample.clock.night\": {}, \"sample.clock.night\": {", DisplayName = "A group twice")]
    [DataRow("\"x-risk\": \"None\"", "\"x-risk\": \"LosesConnection\", \"x-risk\": \"None\"", DisplayName = "A keyword of a schema twice")]
    [DataRow("\"settings\": {", "\"\\ud800\": {}, \"settings\": {", DisplayName = "Half of a character as a name")]
    [DataRow("\"sample.clock.night\": {", "\"\\ud800\": {", DisplayName = "Half of a character as a group")]
    [DataRow("\"The time servers.\"", "\"\\ud800\"", DisplayName = "Half of a character in a schema")]
    public void JsonThatReadersUnderstandDifferently_IsRefused(string text, string replacement)
    {
        Assert.Contains(text, WithSettings);
        Assert.ThrowsExactly<InvalidDataException>(() => Parse(WithSettings.Replace(text, replacement)));
    }

    [TestMethod]
    public void FileAboveTheLimit_IsRefused()
    {
        Assert.AreEqual("sample.clock", Parse(Small.PadRight(ServiceManifest.MaxLength)).Id);
        string message = Assert.ThrowsExactly<InvalidDataException>(() => Parse(Small.PadRight(ServiceManifest.MaxLength + 1))).Message;
        Assert.AreEqual("service.json has more than 131072 bytes.", message);
    }

    [TestMethod]
    public void NetworkWithoutPorts_IsNotTheSameAsNone()
    {
        ServiceManifest manifest = Parse(Small) with { Use = new ServiceRequests { Network = new NetworkRequest() } };
        StringAssert.Contains(manifest.ToJson(), "\"network\": {}");
        Assert.IsNotNull(Parse(manifest.ToJson()).Use.Network);
    }

    [TestMethod]
    [DataRow("\"format\": 1", "\"format\": 3, \"kind\": \"app\"", "service.json has the format 3. This version of Melody reads the formats 1 and 2.")]
    [DataRow("\"format\": 1,", "", "service.json has the format 0.")]
    [DataRow("\"kernel\":", "\"colors\": [\"red\"], \"kernel\":", "colors")]
    [DataRow("\"format\": 1,", "\"format\": 1, \"kind\": \"app\",", "An app offers no contract and sets no condition.")]
    [DataRow("\"format\": 1,", "\"format\": 1, \"kind\": \"game\",", "$.kind")]
    [DataRow("\"id\": \"sample.clock\",", "", "id")]
    [DataRow("\"id\": \"sample.clock\"", "\"id\": \"../clock\"", "'../clock' is not a valid name. It needs at least two words separated by dots")]
    [DataRow("\"network.online\"", "\"online\"", "'online' is not a valid name.")]
    [DataRow("\"1.2.0-beta.1\"", "\"../../1\"", "'../../1' is not a version such as '1.2.0'.")]
    [DataRow("\"1.2.0-beta.1\"", "\"\"", "'' is not a version")]
    [DataRow("\"Clock.Service.dll\"", "\"../Clock.Service.dll\"", "'../Clock.Service.dll' is not the name of an assembly beside this file.")]
    [DataRow("\"Clock.Service.dll\"", "\"--help\"", "'--help' is not the name of an assembly")]
    [DataRow("\"Clock.Service.dll\"", "null", "'' is not the name of an assembly")]
    [DataRow("\"boot\"", "\"later\"", "$.start")]
    [DataRow("\"boot\"", "1", "$.start")]
    [DataRow("\"set-time\"", "\"load-module\"", "$.use.kernel")]
    [DataRow("\"2.3\"", "\"2\"", "The version of a contract is a text such as \"1.0\".")]
    [DataRow("\"2.3\"", "\"0.3\"", "The version of a contract is a text such as \"1.0\".")]
    [DataRow("\"2.3\"", "\"2.-3\"", "The version of a contract is a text such as \"1.0\".")]
    [DataRow("\"ask-time\"", "\"ask/time\"", "'ask/time' is not the name of a permission")]
    [DataRow("\"ask-time\"", "null", "A value is null.")]
    [DataRow("\"input\"", "\"../input\"", "'../input' is not the name of a permission or of a class of devices.")]
    [DataRow("\"mkfs.fat\"", "\"../mkfs.fat\"", "'../mkfs.fat' is not the name of a program. It has only letters, digits")]
    [DataRow("\"mkfs.fat\"", "\"-mkfs\"", "'-mkfs' is not the name of a program.")]
    [DataRow("\"mkfs.fat\"", "\"..\"", "'..' is not the name of a program.")]
    [DataRow("\"mkfs.fat\"", "\"\"", "'' is not the name of a program.")]
    [DataRow("\"mkfs.fat\"", "null", "A value is null.")]
    [DataRow("443", "70000", "70000 is not a port.")]
    [DataRow("\"memoryMiB\": 64", "\"memoryMiB\": -1", "The limit for memory is -1. It has to be greater than 0.")]
    [DataRow("\"openFiles\": 100", "\"openFiles\": 0", "The limit for open files is 0.")]
    [DataRow("[\n    \"network.online\"\n  ]", "[null]", "'' is not a valid name.")]
    [DataRow("\"sha256:6b1f\"", "null", "A value is null.")]
    [DataRow("\"class\": \"input\"", "\"class\": null", "A value is null.")]
    [DataRow("\"waitFor\":", "\"settings\": [{ \"name\": \"servers\", \"description\": \"Time servers\" }], \"waitFor\":", "service.json has settings as an earlier version of Melody has written them. Build the service again")]
    public void WrongFile_IsRefusedWithTheReason(string text, string replacement, string message)
    {
        string json = Large.ReplaceLineEndings("\n");
        Assert.Contains(text, json);
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Parse(json.Replace(text, replacement)));
        StringAssert.Contains(exception.Message, message);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("{")]
    [DataRow("{ \"format\": \"1\" }")]
    public void FileThatIsNoManifest_IsRefused(string json) => StringAssert.StartsWith(Assert.ThrowsExactly<InvalidDataException>(() => Parse(json)).Message, "service.json ");

    [TestMethod]
    public void ContractThatIsThereTwice_IsRefused()
    {
        ServiceManifest manifest = Parse(Large);
        ContractRequest request = manifest.Use.Contracts[0];
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => (manifest with { Provides = [manifest.Provides[0], manifest.Provides[0] with { Version = new(2, 4) }] }).ToJson()).Message, "The service offers sample.clock 2 twice.");
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => (manifest with { Use = new ServiceRequests { Contracts = [request, request] } }).ToJson()).Message, "The service uses sample.network 1 twice.");
        _ = (manifest with { Provides = [manifest.Provides[0], manifest.Provides[0] with { Version = new(3, 0) }] }).ToJson();
    }

    [TestMethod]
    [DataRow("1.0", "1.0", true)]
    [DataRow("1.3", "1.0", true)]
    [DataRow("1.1", "1.3", false)]
    [DataRow("2.0", "1.0", false)]
    public void Version_OfAService_CanServeAClient(string service, string client, bool expected)
    {
        Assert.IsTrue(ContractVersion.TryParse(service, out ContractVersion first));
        Assert.IsTrue(ContractVersion.TryParse(client, out ContractVersion second));
        Assert.AreEqual(expected, first.CanServe(second));
    }

    private static ServiceManifest Parse(string json) => ServiceManifest.Parse(Encoding.UTF8.GetBytes(json));
}
