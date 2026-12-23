// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class SystemLinkTests
{
    [TestMethod]
    [DataRow(SystemMessageKind.Alive, null, "alive")]
    [DataRow(SystemMessageKind.Ready, "os-0123abcd", "ready os-0123abcd")]
    [DataRow(SystemMessageKind.Restart, "dev-1", "restart dev-1")]
    [DataRow(SystemMessageKind.Restart, null, "restart")]
    [DataRow(SystemMessageKind.Reboot, null, "reboot")]
    [DataRow(SystemMessageKind.PowerOff, null, "poweroff")]
    [DataRow(SystemMessageKind.Stop, null, "stop")]
    public void Message_IsAShortText(SystemMessageKind kind, string? generation, string text)
    {
        var message = new SystemMessage(kind, generation);
        Assert.AreEqual(text, message.ToString());
        Assert.IsTrue(SystemMessage.TryParse(text, out SystemMessage parsed));
        Assert.AreEqual(message, parsed);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("Alive")]
    [DataRow("alive ")]
    [DataRow("alive os-1")]
    [DataRow("poweroff\n")]
    [DataRow("ready")]
    [DataRow("ready ")]
    [DataRow("ready ../os")]
    [DataRow("ready os-1 os-2")]
    [DataRow("restart ")]
    [DataRow("7")]
    public void OtherText_IsNoMessage(string text) => Assert.IsFalse(SystemMessage.TryParse(text, out _));

    [TestMethod]
    public void Messages_ArriveInOrder_AlsoAfterTheEndOfTheSender()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        (SystemLink own, OwnedFd socket) = SystemLink.Create();
        using (own)
        {
            Assert.IsFalse(own.TryReceive(out _));
            using (var other = new SystemLink(socket))
            {
                Assert.IsTrue(own.TrySend(new(SystemMessageKind.Stop)));
                Assert.IsTrue(other.TryReceive(out SystemMessage stop));
                Assert.AreEqual(SystemMessageKind.Stop, stop.Kind);
                Assert.IsTrue(other.TrySend(new(SystemMessageKind.Ready, "os-1")));
                Assert.IsTrue(other.TrySend(new(SystemMessageKind.PowerOff)));
            }

            Assert.IsTrue(own.TryReceive(out SystemMessage ready));
            Assert.AreEqual(new(SystemMessageKind.Ready, "os-1"), ready);
            Assert.IsTrue(own.TryReceive(out SystemMessage end));
            Assert.AreEqual(SystemMessageKind.PowerOff, end.Kind);
            Assert.IsFalse(own.TryReceive(out _));
            Assert.IsFalse(own.TrySend(new(SystemMessageKind.Stop)));
        }
    }

    [TestMethod]
    public void Nonsense_DoesNotHideTheNextMessage()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        (SystemLink own, OwnedFd socket) = SystemLink.Create();
        using (own)
        using (socket)
        {
            using FdPin pin = socket.Pin();
            foreach (string text in new[] { "nonsense", new string('x', 1000), "ready", "\0\0" }) UnixSocket.SendMsg(pin.Fd, Encoding.ASCII.GetBytes(text)).ThrowIfError();
            // With a descriptor that nobody wants.
            using (OwnedFd memory = MemFd.Create("unwanted"u8, MemFdFlags.None).ThrowIfError())
            using (FdPin file = memory.Pin()) UnixSocket.SendMsg(pin.Fd, "alive"u8, [file.Fd]).ThrowIfError();
            UnixSocket.SendMsg(pin.Fd, "reboot"u8).ThrowIfError();

            SystemMessage message;
            for (int i = 0; !own.TryReceive(out message) || message.Kind == SystemMessageKind.Alive; i++) Assert.IsLessThan(10, i);
            Assert.AreEqual(SystemMessageKind.Reboot, message.Kind);
        }
    }

    [TestMethod]
    public void NobodyWaits_WhenTheOtherSideDoesNotRead()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux.");
        (SystemLink own, OwnedFd socket) = SystemLink.Create();
        using (own)
        using (socket)
        {
            int count = 0;
            while (own.TrySend(new(SystemMessageKind.Alive))) Assert.IsLessThan(100_000, count++);
            using var other = new SystemLink(socket);
            Assert.IsTrue(other.TryReceive(out _));
        }
    }
}
