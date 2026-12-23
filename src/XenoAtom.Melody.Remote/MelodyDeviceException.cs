// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Remote;

/// <summary>Something that a person or an agent asked for is not possible. It tells what failed, and what to do next.</summary>
public sealed class MelodyDeviceException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What failed, and why.</param>
    /// <param name="nextStep">What to do next, usually with a command that helps.</param>
    /// <param name="innerException">The cause, or <see langword="null"/>.</param>
    public MelodyDeviceException(string message, string nextStep, Exception? innerException = null) : base(message, innerException) => NextStep = nextStep;

    /// <summary>Gets what to do next.</summary>
    public string NextStep { get; }
}
