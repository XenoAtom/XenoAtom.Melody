// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

/// <summary>The data of a service belongs to its id, and System gives it to the user that the service has now. Only root changes owners: the test VM runs these tests.</summary>
[TestClass]
public sealed class StateOwnerTests
{
    private const uint ImageUser = 992, PackageUser = 1_000_003, Stranger = 4242;

    // What the service has made, and what changes: the directory, two folders, two files and two links.
    private static readonly string[] Owned = ["", "file", "folder", "folder/deep", "folder/deep/file", "link-out", "folder/link-folder"];

    [TestMethod]
    [DataRow(ImageUser, PackageUser, DisplayName = "A later image no longer has the service of the package")]
    [DataRow(PackageUser, ImageUser, DisplayName = "A later image has the service that was a package")]
    public void Data_IsGivenToTheUserThatTheServiceHasNow(uint before, uint after)
    {
        WithState(before, (state, outside) =>
        {
            Assert.AreEqual(before, StateOwner.FindOtherOwner(state, after));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => PrivateDirectory.OpenOrCreate(state, after, after), "Any other directory of another owner stays refused.");

            Assert.AreEqual(Owned.Length, StateOwner.GiveTo(state, after));
            foreach (string name in Owned) Assert.AreEqual(after, GetOwner($"{state}/{name}"), name);
            Assert.AreEqual(0u, GetOwner($"{state}/root-file"), "What belongs to root keeps its owner.");
            Assert.AreEqual((Stranger, Stranger, Stranger), (GetOwner(outside), GetOwner($"{outside}/target"), GetOwner($"{outside}/file")), "A link is not followed.");

            Assert.IsNull(StateOwner.FindOtherOwner(state, after));
            Assert.AreEqual(0, StateOwner.GiveTo(state, after), "A second time changes nothing.");
            using OwnedFd opened = PrivateDirectory.OpenOrCreate(state, after, after);
        });
    }

    [TestMethod]
    public void Interruption_LeavesTheDirectoryToNobody_AndEitherUserEndsIt()
    {
        WithState(ImageUser, (state, _) =>
        {
            // Too deep a folder stops the walk in the middle, as a power cut would. A part of the content can have the new user already.
            string deep = $"{state}/deep" + string.Concat(Enumerable.Repeat("/d", StateOwner.MaxDepth));
            Directory.CreateDirectory(deep);
            for (string path = deep; path != state; path = Path.GetDirectoryName(path)!) SetOwner(path, ImageUser);
            IOException error = Assert.ThrowsExactly<IOException>(() => StateOwner.GiveTo(state, PackageUser));
            StringAssert.Contains(error.Message, $"more than {StateOwner.MaxDepth} levels deep");
            Assert.AreEqual(StateOwner.Nobody, StateOwner.FindOtherOwner(state, PackageUser), "The next start does it again.");
            Assert.AreEqual(StateOwner.Nobody, StateOwner.FindOtherOwner(state, ImageUser), "So does the other copy of the system, which goes back to the user from before.");
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => PrivateDirectory.OpenOrCreate(state, ImageUser, ImageUser));

            Directory.Delete($"{state}/deep", recursive: true);
            Assert.IsGreaterThan(0L, StateOwner.GiveTo(state, ImageUser));
            foreach (string name in Owned) Assert.AreEqual(ImageUser, GetOwner($"{state}/{name}"), name);
            Assert.AreEqual(Owned.Length, StateOwner.GiveTo(state, PackageUser));
            foreach (string name in Owned) Assert.AreEqual(PackageUser, GetOwner($"{state}/{name}"), name);
            Assert.IsNull(StateOwner.FindOtherOwner(state, PackageUser));
        });
    }

    [TestMethod]
    public void Owner_IsOnlyAnotherOne_ForADirectoryOfAnotherUser()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        uint user = LinuxProcess.GetEuid();
        string state = Directory.CreateTempSubdirectory("melody-state-").FullName;
        try
        {
            Assert.IsNull(StateOwner.FindOtherOwner($"{state}/missing", user + 1));
            Assert.IsNull(StateOwner.FindOtherOwner(state, user));
            Assert.AreEqual(user == 0 ? (uint?)null : user, StateOwner.FindOtherOwner(state, user + 1), "A directory of root is no other owner.");

            // Its parent is /tmp, which belongs to root, so an ordinary user can walk it too.
            File.WriteAllText($"{state}/file", "data");
            Assert.AreEqual(0, StateOwner.GiveTo(state, user));
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    /// <summary>Makes the state directory of a service, as the user <paramref name="owner"/> leaves it, and a folder of somebody else beside it.</summary>
    private static void WithState(uint owner, Action<string, string> test)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || LinuxProcess.GetEuid() != 0) Assert.Inconclusive("Requires Linux and root, which the test VM has.");
        string state = Directory.CreateTempSubdirectory("melody-state-").FullName;
        string outside = Directory.CreateTempSubdirectory("melody-outside-").FullName;
        try
        {
            File.WriteAllText($"{outside}/target", "not of the service");
            File.WriteAllText($"{outside}/file", "not of the service");
            SetOwner(outside, Stranger);
            SetOwner($"{outside}/target", Stranger);
            SetOwner($"{outside}/file", Stranger);

            Directory.CreateDirectory($"{state}/folder/deep");
            File.WriteAllText($"{state}/file", "data");
            File.WriteAllText($"{state}/folder/deep/file", "data");
            File.CreateSymbolicLink($"{state}/link-out", $"{outside}/target");
            Directory.CreateSymbolicLink($"{state}/folder/link-folder", outside);
            File.WriteAllText($"{state}/root-file", "of root");
            foreach (string name in Owned) SetOwner($"{state}/{name}", owner);
            test(state, outside);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    private static void SetOwner(string path, uint owner) =>
        LinuxFs.FchownAt(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), owner, owner, 0x100 /* AT_SYMLINK_NOFOLLOW */).ThrowIfError($"chown {path}");

    private static uint GetOwner(string path)
    {
        LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow, StatxMask.Uid, out StatxBuffer stat).ThrowIfError($"stat {path}");
        return stat.Uid;
    }
}
