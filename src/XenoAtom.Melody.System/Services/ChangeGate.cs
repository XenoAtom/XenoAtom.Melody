// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Lets only one change of the machine run at a time: a deployment, a set of packages, the deletion of data, a copy of the system, the start of another generation, or the settings. It tells everybody else what runs.
/// </summary>
/// <remarks>
/// <para>Everything runs on the loop of the <see cref="ServiceManager"/>. Whoever changes something takes the gate before the first <c>await</c> that another change could use, and gives it back in a <c>finally</c>.</para>
/// <para>The end of the machine never waits for the gate.</para>
/// </remarks>
/// <param name="loop">The loop of the manager.</param>
internal sealed class ChangeGate(ServiceLoop loop)
{
    private Pass? _holder;
    private bool _isEnding;

    /// <summary>
    /// Is raised on the loop after a change has ended, for what had to wait. The one who has seen the result of the change can already have begun the next one, so a handler looks at <see cref="Busy"/> again.
    /// </summary>
    internal event Action? Opened;

    /// <summary>Gets what runs now and what to do, as a text for people, or <see langword="null"/> when a change can begin.</summary>
    internal string? Busy => _isEnding ? "System is stopping. Try again after the next start." : _holder?.Text;

    /// <summary>Stops admitting changes as soon as System decides to end. It does not wait for the owner of the gate.</summary>
    internal void BeginEnd() => _isEnding = true;

    /// <summary>Does something as soon as no change runs: now, or after the end of the one that runs. When System ends before, it never does it.</summary>
    /// <param name="action">What to do. It runs on the loop, while the gate is open.</param>
    internal void WhenOpen(Action action)
    {
        if (!loop.IsCurrent) throw new InvalidOperationException($"The {nameof(ChangeGate)} can only be used on the loop.");
        if (_isEnding) return;
        if (_holder is null) action();
        else Opened += Try;

        void Try()
        {
            if (_holder is not null) return;
            Opened -= Try;
            if (!_isEnding) action();
        }
    }

    /// <summary>Refuses a change while another one runs.</summary>
    /// <param name="code">The code of the error, which each contract has for this case.</param>
    /// <exception cref="JsonRpcException">Another change runs. The message is <see cref="Busy"/>.</exception>
    internal void ThrowIfBusy(int code)
    {
        if (!loop.IsCurrent) throw new InvalidOperationException($"The {nameof(ChangeGate)} can only be used on the loop.");
        if (Busy is { } busy) throw new JsonRpcException(code, busy);
    }

    /// <summary>Begins a change.</summary>
    /// <param name="text">What runs, and what the others do meanwhile. It becomes <see cref="Busy"/>.</param>
    /// <param name="code">The code of the error, which each contract has for this case.</param>
    /// <returns>The right to change something, until it is disposed.</returns>
    /// <exception cref="JsonRpcException">Another change runs. The message is <see cref="Busy"/>.</exception>
    internal Pass Enter(string text, int code)
    {
        ThrowIfBusy(code);
        return _holder = new Pass(this, text);
    }

    private void Leave(Pass pass)
    {
        if (!loop.IsCurrent) throw new InvalidOperationException($"The {nameof(ChangeGate)} can only be used on the loop.");
        if (_holder != pass) return;
        _holder = null;

        // Later, so that the owner of the pass can first tell its result.
        loop.Post(static state => ((ChangeGate)state!).Opened?.Invoke(), this);
    }

    /// <summary>The right to change something. Only one exists at a time.</summary>
    internal sealed class Pass(ChangeGate gate, string text) : IDisposable
    {
        internal string Text => text;

        /// <summary>Ends the change. A second call does nothing.</summary>
        public void Dispose() => gate.Leave(this);
    }
}
