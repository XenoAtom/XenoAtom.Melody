// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Graphics.Surfaces;

namespace XenoAtom.Melody.Graphics.Tests;

[TestClass]
public sealed class SurfaceStackTests
{
    [TestMethod]
    public void NewSurface_IsInFront_AndEachOneHasItsTurn()
    {
        var stack = new SurfaceStack<string>();
        Assert.IsNull(stack.Front);
        Assert.IsFalse(stack.IsWaiting);
        stack.BringNextToFront();

        stack.Add("a", "app.a");
        stack.Add("b", "app.b");
        stack.Add("c", "app.c");
        Assert.AreEqual("c b a", string.Join(' ', stack.Surfaces));
        List<string?> fronts = [];
        for (int i = 0; i < 4; i++)
        {
            stack.BringNextToFront();
            fronts.Add(stack.Front);
        }
        Assert.AreEqual("b a c b", string.Join(' ', fronts));

        Assert.IsTrue(stack.Remove("b"));
        Assert.IsFalse(stack.Remove("b"));
        Assert.AreEqual("a", stack.Front);
        Assert.AreEqual("app.a app.c", string.Join(' ', stack.Apps));
    }

    [TestMethod]
    public void AfterACrash_EachAppGetsItsPlaceAgain()
    {
        var stack = new SurfaceStack<string>(["app.front", "app.middle", "app.back"]);
        Assert.IsTrue(stack.IsWaiting);

        // They come back in another order. Nobody gets the keys until the one in front is there.
        stack.Add("back", "app.back");
        stack.Add("middle", "app.middle");
        Assert.IsNull(stack.Front);
        Assert.IsTrue(stack.IsWaiting);

        // Another surface of an app that was behind cannot use the pause.
        stack.Add("trick", "app.back");
        Assert.IsNull(stack.Front);

        stack.Add("front", "app.front");
        Assert.IsFalse(stack.IsWaiting);
        Assert.AreEqual("front middle back trick", string.Join(' ', stack.Surfaces));
    }

    [TestMethod]
    public void AnAppThatDoesNotComeBack_LosesItsPlace()
    {
        var stack = new SurfaceStack<string>(["app.gone", "app.back"]);
        stack.Add("back", "app.back");
        Assert.AreEqual("app.gone app.back", string.Join(' ', stack.Apps));

        stack.StopWaiting();
        Assert.AreEqual("back", stack.Front);
        Assert.AreEqual("app.back", string.Join(' ', stack.Apps));

        // It is now an app like any other.
        stack.Add("late", "app.gone");
        Assert.AreEqual("late", stack.Front);
    }

    [TestMethod]
    public void NewApp_AndAltTab_DoNotWait()
    {
        var stack = new SurfaceStack<string>(["app.front", "app.back"]);
        stack.Add("new", "app.new");
        Assert.AreEqual("new", stack.Front);

        stack = new SurfaceStack<string>(["app.front", "app.back"]);
        stack.Add("back", "app.back");
        stack.BringNextToFront();
        Assert.AreEqual("back", stack.Front);
    }
}
