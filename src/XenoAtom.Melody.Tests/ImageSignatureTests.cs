// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class ImageSignatureTests
{
    private static readonly ECDsa s_key = ECDsa.Create(ECCurve.NamedCurves.nistP256), s_other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly byte[] s_image = """{ "format": 1, "commandLine": "quiet" }"""u8.ToArray();

    [TestMethod]
    public void An_image_is_accepted_with_a_key_that_is_trusted()
    {
        string signature = ImageSignature.Sign(s_image, s_key);
        Assert.IsTrue(ImageSignature.Verify(s_image, signature, [GetPublicKey(s_key)], out string? problem));
        Assert.IsNull(problem);
        Assert.IsTrue(ImageSignature.Verify(s_image, signature, [GetPublicKey(s_other), GetPublicKey(s_key)], out _), "Any of the keys can have signed it.");
        Assert.IsTrue(ImageSignature.Verify(s_image, signature + "\r\n", [GetPublicKey(s_key)], out _), "An editor can add the end of the line.");
    }

    [TestMethod]
    public void A_signature_of_OpenSSL_is_accepted()
    {
        // openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out image.pem
        // openssl dgst -sha256 -sign image.pem image.json | openssl base64 -A
        const string publicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEKl8C9zC2f1qK+WydjPaiylEWUzhbgxva1Vth6k2PyiK6kM+LLsehZq8szSqJco2nLhxDB/2KjuoBRsQ0qKaYbw==";
        const string signature = "MEQCIBkhyv9ytyaOyaQyv8+wmtEFr3ywe4/6J/hgc4gOtYYCAiBYq2N+wVfZUPeEtE/PPnsaqB30UXLcCG3JKN27LtK12Q==";
        Assert.IsTrue(ImageSignature.Verify(s_image, signature, [publicKey], out _));
    }

    [TestMethod]
    public void Another_key_is_refused()
    {
        AssertRefused("No key that the running image trusts has signed this image.json.", s_image, ImageSignature.Sign(s_image, s_other), GetPublicKey(s_key));
    }

    [TestMethod]
    public void One_changed_byte_is_refused()
    {
        string signature = ImageSignature.Sign(s_image, s_key);
        for (int i = 0; i < s_image.Length; i++)
        {
            byte[] changed = [.. s_image];
            changed[i] ^= 1;
            AssertRefused("No key that the running image trusts", changed, signature, GetPublicKey(s_key));
        }

        AssertRefused("No key that the running image trusts", [.. s_image, (byte)'\n'], signature, GetPublicKey(s_key));
        AssertRefused("No key that the running image trusts", [], signature, GetPublicKey(s_key));
    }

    [TestMethod]
    public void A_broken_signature_is_refused()
    {
        byte[] signature = Convert.FromBase64String(ImageSignature.Sign(s_image, s_key));
        for (int i = 0; i < signature.Length; i++)
        {
            byte[] changed = [.. signature];
            changed[i] ^= 0x81;
            AssertRefused("No key that the running image trusts", s_image, Convert.ToBase64String(changed), GetPublicKey(s_key));
            if (i > 0) AssertRefused("No key that the running image trusts", s_image, Convert.ToBase64String(signature, 0, i), GetPublicKey(s_key));
        }

        // Another format of the same signature, zeros, and what is no Base64 or too long.
        AssertRefused("No key that the running image trusts", s_image, Convert.ToBase64String(s_key.SignData(s_image, HashAlgorithmName.SHA256)), GetPublicKey(s_key));
        AssertRefused("No key that the running image trusts", s_image, Convert.ToBase64String(new byte[64]), GetPublicKey(s_key));
        foreach (string text in new[] { "?", "AAA", "é", "-----BEGIN SIGNATURE-----", new string('A', 1 << 20) })
            AssertRefused("The signature of the image is damaged.", s_image, text, GetPublicKey(s_key));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" \n")]
    public void An_image_without_a_signature_is_refused(string? signature) =>
        AssertRefused("The image is not signed.", s_image, signature, GetPublicKey(s_key));

    [TestMethod]
    public void No_key_accepts_nothing()
    {
        string signature = ImageSignature.Sign(s_image, s_key);
        AssertRefused("The running image trusts no key", s_image, signature);

        // Keys that are not valid, also one for another curve that has really signed the image.
        using ECDsa large = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        AssertRefused("No key that the running image trusts", s_image, signature, null!, "", "?", "AAAA", GetPublicKey(s_key)[..^8]);
        AssertRefused("The signature of the image is damaged.", s_image, ImageSignature.Sign(s_image, large), GetPublicKey(large));
        Assert.IsTrue(ImageSignature.Verify(s_image, signature, ["?", GetPublicKey(s_key)], out _), "A wrong key does not hide a right one.");
    }

    private static void AssertRefused(string expected, byte[] image, string? signature, params string[] keys)
    {
        Assert.IsFalse(ImageSignature.Verify(image, signature, keys, out string? problem));
        Assert.StartsWith(expected, problem);
    }

    private static string GetPublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
}
