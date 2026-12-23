// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class ImageTrustTests
{
    private static readonly string s_hash = new('a', 64), s_key = CreateKey(ECCurve.NamedCurves.nistP256);

    [TestMethod]
    public void Trust_ReachesTheMachineInThePolicy()
    {
        var image = new ImageTrust { Owners = [new("XenoAtom", PermissionLevel.Normal), new("other", PermissionLevel.Sensitive)], Certificates = [s_hash], ImageKeys = [s_key] };
        var extension = new ImageTrust { Owners = [new("xenoatom", PermissionLevel.Restricted)], Certificates = [s_hash], ImageKeys = [s_key] };
        ServicePolicy policy = ServicePolicy.Parse(Encoding.UTF8.GetBytes(Build(new ImageDeclaration { Trust = image }.Add(new ImageDeclaration { Trust = extension })).Policy!.ToJson()));

        Assert.AreEqual(new TrustedOwner("xenoatom", PermissionLevel.Restricted), policy.Trust.FindOwner("XenoAtom"), "The last one counts.");
        Assert.HasCount(2, policy.Trust.Owners);
        Assert.IsNull(policy.Trust.FindOwner("somebody"));
        Assert.AreEqual(s_hash, Assert.ContainsSingle(policy.Trust.Certificates));
        Assert.AreEqual(s_key, Assert.ContainsSingle(policy.Trust.ImageKeys));
    }

    [TestMethod]
    public void ImageThatTrustsNobody_SaysNothing()
    {
        string json = Build(new ImageDeclaration()).Policy!.ToJson();
        Assert.DoesNotContain("trust", json);
        Assert.IsEmpty(ServicePolicy.Parse(Encoding.UTF8.GetBytes(json)).Trust.Owners);
    }

    [TestMethod]
    public void WrongTrust_IsRefused()
    {
        AssertRefused(new() { Owners = [new("a/b", PermissionLevel.Normal)] }, "The trusted owner 'a/b' is not a name on nuget.org.");
        AssertRefused(new() { Owners = [new("", PermissionLevel.Normal)] }, "The trusted owner '' is not a name on nuget.org.");
        AssertRefused(new() { Owners = [new("XenoAtom", PermissionLevel.Development)] }, "The owner XenoAtom is trusted with the level Development. It has to be Normal, Sensitive or Restricted.");
        AssertRefused(new() { Certificates = [s_hash.ToUpperInvariant()] }, $"The package certificate '{s_hash.ToUpperInvariant()}' is not a SHA-256: 64 hexadecimal digits in lower case.");
        byte[] unknownCurve = Convert.FromBase64String(s_key);
        unknownCurve[22] = 0x7f; // The end of 1.2.840.10045.3.1.7
        foreach (string key in new[] { "", "abc", "AAAA", CreateKey(ECCurve.NamedCurves.nistP384), s_key[..^8], Convert.ToBase64String(unknownCurve) })
            AssertRefused(new() { ImageKeys = [key] }, DescribeWrongKey(key));

        // A point outside the curve: only the cryptography of the system finds it, which System does not load at its start. The build refuses it, and a signature check trusts it for nothing.
        byte[] outside = Convert.FromBase64String(s_key);
        outside[^1] ^= 1;
        string key2 = Convert.ToBase64String(outside);
        Assert.AreEqual($"PLAN007: {DescribeWrongKey(key2)}", Assert.ContainsSingle(Build(new ImageDeclaration { Trust = new() { ImageKeys = [key2] } }).Errors).ToString());
        string policy = (Build(new ImageDeclaration()).Policy! with { Trust = new() { ImageKeys = [key2] } }).ToJson();
        Assert.AreEqual(key2, Assert.ContainsSingle(ServicePolicy.Parse(Encoding.UTF8.GetBytes(policy)).Trust.ImageKeys));
        using (var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            Assert.IsFalse(ImageSignature.Verify("{}"u8, ImageSignature.Sign("{}"u8, signer), [key2], out string? problem));
            StringAssert.StartsWith(problem, "No key that the running image trusts has signed");
        }

        static void AssertRefused(ImageTrust trust, string message)
        {
            Assert.AreEqual($"PLAN007: {message}", Assert.ContainsSingle(Build(new ImageDeclaration { Trust = trust }).Errors).ToString());
            string json = (Build(new ImageDeclaration()).Policy! with { Trust = trust }).ToJson();
            Assert.Contains(message, Assert.ThrowsExactly<InvalidDataException>(() => ServicePolicy.Parse(Encoding.UTF8.GetBytes(json))).Message);
        }
    }

    private static string DescribeWrongKey(string key) => $"The image key '{key}' is not a public key for ECDSA with the curve P-256, as a SubjectPublicKeyInfo in Base64. 'melody-builder sign' shows the right one.";

    private static BootPlanResult Build(ImageDeclaration image) => BootPlanBuilder.Build(image with { Targets = [new("main", []) { IsDefault = true }] }, []);

    private static string CreateKey(ECCurve curve)
    {
        using var key = ECDsa.Create(curve);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }
}
