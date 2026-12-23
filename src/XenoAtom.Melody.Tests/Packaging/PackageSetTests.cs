// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Packaging;

[TestClass]
public sealed class PackageSetTests
{
    private static readonly PackageEntry s_clock = new("sample.clock", "1.2.0", new string('6', 64), 1_000_001, "nuget.org/XenoAtom", ["listen:7000"]);

    [TestMethod]
    public void Set_IsWrittenAndRead()
    {
        PackageSet set = new(1, 7, 6, new(2027, 1, 14, 9, 12, 0, TimeSpan.Zero), "install sample.clock 1.2.0", [s_clock]), read = PackageSet.Parse(set.ToJson());
        Assert.AreEqual(set with { Packages = read.Packages }, read);
        Assert.AreEqual(s_clock with { Accepted = read.Packages[0].Accepted }, read.Find("sample.clock"));
        Assert.AreEqual("listen:7000", Assert.ContainsSingle(read.Packages[0].Accepted));
        Assert.IsNull(read.Find("sample.other"));
        Assert.IsNull(PackageSet.Empty.FindProblem());
    }

    [TestMethod]
    public void WrongPackage_IsRefused()
    {
        AssertRefused("'../clock' is not the id of a package", s_clock with { Id = "../clock" });
        AssertRefused("is not a version", s_clock with { Version = "1.2.0/.." });
        AssertRefused("is not a version", s_clock with { Version = "1.2.0-" });
        AssertRefused("is not a SHA-256", s_clock with { Sha256 = "6b1f0c2a" });
        AssertRefused("has the user id 0", s_clock with { User = 0 });
        AssertRefused("has the user id 900", s_clock with { User = 900 });
        AssertRefused("has the user id 1100000", s_clock with { User = 1_100_000 });
        AssertRefused("is not a source", s_clock with { Source = "image" });
        AssertRefused("is not a source", s_clock with { Source = "nuget.org/a/b" });
        AssertRefused("an accepted right that is not one", s_clock with { Accepted = [null!] });
        AssertRefused("an accepted right that is not one", s_clock with { Accepted = ["a\nb"] });
        AssertRefused("an accepted right that is not one", s_clock with { Accepted = null! });
        AssertRefused("is there twice", s_clock, s_clock with { User = 1_000_002 });
        AssertRefused("Two packages have the user id 1000001", s_clock, s_clock with { Id = "sample.other" });
        AssertRefused("A package is null", (PackageEntry)null!);

        static void AssertRefused(string message, params PackageEntry[] packages) => Assert.Contains(message, Create(packages).FindProblem()!);
    }

    [TestMethod]
    public void ListOfPackages_FitsIntoOneMessage()
    {
        PackageSet Create(int count) => PackageSetTests.Create([.. Enumerable.Range(1, count).Select(static i => s_clock with { Id = $"sample.package-{i}", User = PackageEntry.FirstUser + i })]);
        Assert.IsNull(Create(100).FindProblem(), "A machine can have at least a hundred packages.");
        Assert.Contains("Remove a package first", Assert.ThrowsExactly<InvalidDataException>(() => Create(1000).ToJson()).Message);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("[]")]
    [DataRow("""{ "format": 2 }""")]
    [DataRow("""{ "format": 1, "number": 1, "previous": 0, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": null }""")]
    [DataRow("""{ "format": 1, "number": 1, "previous": 1, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": [] }""")]
    [DataRow("""{ "format": 1, "number": -1, "previous": 0, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": [] }""")]
    [DataRow("""{ "format": 1, "number": 1, "previous": 0, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": [], "other": 1 }""")]
    [DataRow("""{ "format": 1, "number": 0, "previous": 9, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": [] }""")]
    [DataRow("""{ "format": 1, "number": 0, "previous": 0, "time": "2027-01-14T09:12:00Z", "reason": "", "packages": [{ "id": "sample.clock", "version": "1.2.0", "sha256": "6666666666666666666666666666666666666666666666666666666666666666", "user": 1000001, "source": "pc", "accepted": [] }] }""")]
    public void DamagedSet_IsRefused(string json) => Assert.ThrowsExactly<InvalidDataException>(() => PackageSet.Parse(Encoding.UTF8.GetBytes(json)));

    [TestMethod]
    public void Current_IsOneNumber()
    {
        Assert.AreEqual(7, PackageLayout.ParseCurrent("7"));
        Assert.AreEqual(7, PackageLayout.ParseCurrent("7\n"));
        foreach (string wrong in new[] { "", "-1", "../7", "7 8", "99999999999", "\0\0" }) Assert.IsNull(PackageLayout.ParseCurrent(wrong), wrong);
    }

    [TestMethod]
    public void Source_IsTrustedAsTheImageSays()
    {
        var trust = new ImageTrust { Owners = [new("XenoAtom", PermissionLevel.Sensitive)] };
        Assert.AreEqual(PermissionLevel.Development, PackageSource.GetLevel("pc", trust, isDevelopment: true));
        Assert.IsNull(PackageSource.GetLevel("pc", trust, isDevelopment: false));
        Assert.AreEqual(PermissionLevel.Sensitive, PackageSource.GetLevel(PackageSource.FromOwner("xenoatom"), trust, isDevelopment: true));
        Assert.IsNull(PackageSource.GetLevel("nuget.org/somebody", trust, isDevelopment: true));
        Assert.IsNull(PackageSource.GetLevel("image", trust, isDevelopment: true));
    }

    /// <summary>From the lowest to the highest one, as NuGet orders them.</summary>
    [TestMethod]
    public void Versions_AreOrdered()
    {
        string[] versions = ["0.9", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.2", "1.0.0-alpha.10", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0", "1.0.0.1", "1.2.0-1", "1.2.0-99999999999999999999", "1.2.0-a", "1.2.0", "1.10.0"];
        for (int i = 0; i < versions.Length; i++)
        {
            for (int j = 0; j < versions.Length; j++) Assert.AreEqual(Math.Sign(i.CompareTo(j)), Math.Sign(PackageVersion.Parse(versions[i])!.CompareTo(PackageVersion.Parse(versions[j]))), $"{versions[i]} and {versions[j]}");
        }
        foreach ((string left, string right) in new[] { ("1", "1.0.0.0"), ("1.0.0+a", "1.0.0+b"), ("1.0.0-RC.1", "1.0.0-rc.01") }) Assert.AreEqual(0, PackageVersion.Parse(left)!.CompareTo(PackageVersion.Parse(right)), left);
        foreach (string? wrong in new[] { null, "", "a", "1.", "1.0.0-", "1.0.0-a..b", "1.0.0-a_b", "1.2.3.4.5", "1.99999999999", "-1", "1 .0" }) Assert.IsNull(PackageVersion.Parse(wrong), wrong);
    }

    private static PackageSet Create(PackageEntry[] packages) => PackageSet.Empty with { Number = 1, Packages = packages };
}
