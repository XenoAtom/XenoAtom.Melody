// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using XenoAtom.Logging;

namespace XenoAtom.Melody.Dashboard.Tests;

[TestClass]
public sealed class DashboardViewTests
{
    private static readonly DashboardState s_state = new() { Services = [Samples.Service("melody.log")], Messages = [Samples.Message("Hello")] };

    [TestMethod]
    public void EveryPartOfTheState_ChangesThePicture()
    {
        uint[] picture = Samples.Draw(s_state);
        CollectionAssert.AreEqual(picture, Samples.Draw(s_state with { }));
        (string Name, DashboardState State)[] changes =
        [
            ("service", s_state with { Services = [Samples.Service("melody.display")] }),
            ("state of a service", s_state with { Services = [Samples.Service("melody.log", ServiceState.Failed)] }),
            ("restarts", s_state with { Services = [Samples.Service("melody.log", restarts: 2)] }),
            ("services fault", s_state with { ServicesFault = "No services" }),
            ("message", s_state with { Messages = [Samples.Message("Hallo")] }),
            ("level", s_state with { Messages = [Samples.Message("Hello", LogLevel.Error)] }),
            ("messages fault", s_state with { MessagesFault = "No log" }),
            ("address", s_state with { Address = "10.0.2.15" }),
            ("time", s_state with { Time = Samples.Time }),
            ("time zone", s_state with { Zone = Samples.Zone }),
            ("PC", s_state with { Controllers = "DESK" }),
            ("two PCs", s_state with { Controllers = "DESK, laptop" }),
            ("pointer on the demo", s_state with { Hovered = DashboardButton.Demo }),
            ("pointer on the settings", s_state with { Hovered = DashboardButton.Settings }),
            ("demo starts", s_state with { Starting = DashboardButton.Demo }),
            ("settings start", s_state with { Starting = DashboardButton.Settings }),
            ("fault of an app", s_state with { StartFault = "It has no driver." }),
        ];
        uint[][] pictures = [picture, .. changes.Select(static change => Samples.Draw(change.State))];
        for (int i = 0; i < pictures.Length; i++)
        {
            for (int other = 0; other < i; other++) CollectionAssert.AreNotEqual(pictures[other], pictures[i], $"{changes[i - 1].Name} looks like picture {other}");
        }
    }

    /// <summary>The times of the services and of the messages are in the same zone as the one of the machine. So a person can compare them.</summary>
    [TestMethod]
    public void EachTime_IsInTheZoneOfTheMachine()
    {
        Assert.AreEqual("05:17 UTC", DashboardView.DescribeTime(new() { Time = Samples.Time }));
        Assert.AreEqual("10:47", DashboardView.DescribeTime(new() { Time = Samples.Time, Zone = Samples.Zone }));
        Assert.AreEqual("", DashboardView.DescribeTime(new() { Zone = Samples.Zone }));

        TimeSpan offset = Samples.Zone.BaseUtcOffset;
        DashboardState moved = s_state with
        {
            Services = [.. s_state.Services.Select(service => service with { Since = service.Since + offset })], Messages = [.. s_state.Messages.Select(message => message with { Time = message.Time + offset })],
        };
        CollectionAssert.AreEqual(Samples.Draw(moved), Samples.Draw(s_state with { Zone = Samples.Zone }));
    }

    [TestMethod]
    public void Text_HasTheDotsOfTheFont()
    {
        var pixels = new uint[16 * 16];
        new Canvas(pixels, 16, 16).DrawText("I", new Rectangle(0, 0, 16, 16), 0xFFFFFF, scale: 2);
        ReadOnlySpan<byte> glyph = BitmapFont8x8.GetGlyph('I');
        for (int i = 0; i < pixels.Length; i++) Assert.AreEqual((glyph[i / 32] & (0x80 >> (i % 16 / 2))) != 0 ? 0xFFFFFFu : 0, pixels[i], $"{i}");
    }

    [TestMethod]
    [DataRow(1, 1)]
    [DataRow(1, 4000)]
    [DataRow(4000, 1)]
    [DataRow(64, 48)]
    [DataRow(640, 480)]
    [DataRow(3840, 2160)]
    public void ScreenOfAnySize_HasAPicture(int width, int height)
    {
        DashboardState state = new()
        {
            Services = [.. Enumerable.Range(0, 100).Select(static i => Samples.Service($"service.{i}"))],
            Messages = [.. Enumerable.Range(0, 200).Select(static i => Samples.Message($"{i} {new string('x', 500)}"))],
            Address = new string('9', 1000),
            Controllers = new string('c', 1000),
            StartFault = new string('?', 1000),
        };
        uint[] picture = Samples.Draw(state, width, height);
        Assert.DoesNotContain(0u, picture, "A pixel was not drawn, so it still has what an earlier image had.");
    }

    [TestMethod]
    public void HostileText_IsOneLineOfTheFont()
    {
        // A message is written by any program.
        uint[] picture = Samples.Draw(new() { Messages = [Samples.Message("a\u001b[2J\u0000\ud800")] });
        CollectionAssert.AreEqual(picture, Samples.Draw(new() { Messages = [Samples.Message("a?[2J??\r\nsecond line")] }));
    }

    [TestMethod]
    public void MoreThanThePlace_ShowsTheNewestMessages_AndCountsTheServices()
    {
        DashboardState many = new() { Messages = [.. Enumerable.Range(0, 200).Select(static i => Samples.Message($"number {i}"))], Services = [.. Enumerable.Range(0, 100).Select(static i => Samples.Service($"service.{i}"))] };
        uint[] picture = Samples.Draw(many);
        CollectionAssert.AreEqual(picture, Samples.Draw(many with { Messages = [.. many.Messages.Skip(100)] }), "The old ones have no place.");
        CollectionAssert.AreNotEqual(picture, Samples.Draw(many with { Messages = [.. many.Messages.SkipLast(1)] }));
        CollectionAssert.AreNotEqual(picture, Samples.Draw(many with { Services = [.. many.Services.SkipLast(1)] }), "The number of the services without a place has changed.");
    }
}
