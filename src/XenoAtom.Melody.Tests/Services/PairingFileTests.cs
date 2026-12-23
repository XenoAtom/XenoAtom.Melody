// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class PairingFileTests
{
    private static readonly string s_pcKey = new('a', 64);

    [TestMethod]
    public void File_IsWrittenAndRead()
    {
        PairingFile file = PairingFile.Create("melody-vm", s_pcKey);
        PairingFile read = PairingFile.Parse(file.ToJson());
        Assert.AreEqual("melody-vm", read.Name);
        Assert.AreEqual(s_pcKey, read.PcKey);
        CollectionAssert.AreEqual(file.MachineKey, read.MachineKey);
        Assert.IsLessThan(PairingFile.MaxLength / 8, file.ToJson().Length);

        using X509Certificate2 certificate = read.CreateCertificate();
        Assert.IsTrue(certificate.HasPrivateKey);
        Assert.AreEqual("CN=melody-vm", certificate.Subject);
        Assert.AreEqual(file.GetMachineKeyHash(), PublicKeyHash.Compute(certificate));
        Assert.AreNotEqual(file.GetMachineKeyHash(), PairingFile.Create("melody-vm", s_pcKey).GetMachineKeyHash(), "Each machine has a key of its own.");
    }

    [TestMethod]
    [DataRow("melody-vm", "../vm", "'../vm' is not the name of a machine.")]
    [DataRow("melody-vm", "", "'' is not the name of a machine.")]
    [DataRow("\"format\": 1", "\"format\": 2", "has the format 2.")]
    [DataRow("\"format\": 1", "\"format\": 1, \"later\": true", "cannot be read: it is wrong at line 2")]
    [DataRow("aaaa", "AAAA", "The key of the PC is not a SHA-256")]
    [DataRow("\"machineKey\": \"", "\"machineKey\": \"AAAA", "The key of the machine cannot be read.")]
    [DataRow("\"machineKey\": \"", "\"machineKey\": \"?", "cannot be read: it is wrong at line 4")]
    [DataRow("}", "", "cannot be read: it is wrong at line")]
    public void WrongFile_IsRefusedWithoutItsKey(string text, string replacement, string message)
    {
        PairingFile file = PairingFile.Create("melody-vm", s_pcKey);
        string json = Encoding.UTF8.GetString(file.ToJson());
        Assert.Contains(text, json);
        var exception = Assert.ThrowsExactly<InvalidDataException>(() => PairingFile.Parse(Encoding.UTF8.GetBytes(json.Replace(text, replacement))));
        StringAssert.Contains(exception.Message, message);
        Assert.DoesNotContain(Convert.ToBase64String(file.MachineKey)[..16], exception.ToString());
        Assert.DoesNotContain(Convert.ToBase64String(file.MachineKey)[..16], file.ToString());
    }

    [TestMethod]
    public void WrongValues_AreNotPaired()
    {
        Assert.ThrowsExactly<ArgumentException>(() => PairingFile.Create("Melody", s_pcKey));
        Assert.ThrowsExactly<ArgumentException>(() => PairingFile.Create("melody", "a"));
    }

    [TestMethod]
    public void OnlyTheExpectedKey_Matches()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256), other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using X509Certificate2 certificate = PairingFile.CreateCertificate("one", key), sameKey = PairingFile.CreateCertificate("two", key), otherKey = PairingFile.CreateCertificate("one", other);
        string expected = PublicKeyHash.Compute(key);
        Assert.IsTrue(PublicKeyHash.Matches(certificate, expected));
        Assert.IsTrue(PublicKeyHash.Matches(sameKey, expected), "Only the key matters, not the name.");
        Assert.IsFalse(PublicKeyHash.Matches(otherKey, expected));
        Assert.IsFalse(PublicKeyHash.Matches(null, expected));
        Assert.ThrowsExactly<ArgumentException>(() => PublicKeyHash.Matches(certificate, string.Empty), "A forgotten key must never accept anybody.");
    }
}
