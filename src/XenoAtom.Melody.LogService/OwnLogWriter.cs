// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService;

/// <summary>
/// Keeps the messages of the log service itself, from any thread, until the <see cref="LogServer"/> stores them. They have the form of the packets of the other processes.
/// </summary>
/// <remarks>What stores the messages writes none here: a failure of the store goes to the error output.</remarks>
/// <param name="onAdded">Called after each message, on the thread that wrote it.</param>
internal sealed class OwnLogWriter(Action onAdded) : LogWriter
{
    internal const int MaxWaiting = 256;
    private const int MaxMessageSize = 8 * 1024;

    private readonly Lock _gate = new();
    private readonly byte[] _buffer = new byte[MaxMessageSize];
    private readonly Queue<byte[]> _waiting = [];
    private uint _lost;

    internal bool TryTake([NotNullWhen(true)] out byte[]? packet)
    {
        lock (_gate) return _waiting.TryDequeue(out packet);
    }

    protected override void Log(LogMessage logMessage)
    {
        lock (_gate)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(_buffer, _lost);
            if (_waiting.Count == MaxWaiting || !LogRecord.TryEncodeTruncated(logMessage, _buffer.AsSpan(LogServiceProtocol.HeaderSize), out int length))
            {
                if (_lost < uint.MaxValue) _lost++;
                return;
            }

            _waiting.Enqueue(_buffer.AsSpan(0, LogServiceProtocol.HeaderSize + length).ToArray());
            _lost = 0;
        }

        onAdded();
    }
}
