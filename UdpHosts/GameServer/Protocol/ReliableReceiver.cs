#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace GameServer.Protocol;

/// <summary>
///     The receiving side of a reliable channel, the way the 1962 client receives its own: frames that arrive past a
///     gap wait until the gap is filled, messages are handed on in order, the frames of a split message are joined
///     once they are all there, and the ack says what arrived. Frames 256 or more ahead of the next one to hand on
///     are dropped without an ack, the client sends them again.
/// </summary>
internal sealed class ReliableReceiver
{
    public const int Window = 256;

    /// <summary>The largest message the frames of a split message may add up to.</summary>
    public const int MaxMessageSize = 1 << 20;

    private readonly GamePacket?[] _frames = new GamePacket?[Window];
    private readonly List<GamePacket> _splitFrames = [];
    private readonly Queue<GamePacket> _delivered = new();
    private int _splitSize;

    public ReliableReceiver(ushort sequenceStart)
    {
        NextToDeliver = sequenceStart;
    }

    public enum Outcome
    {
        Accepted,
        Duplicate,
        OutsideWindow,
        TooLarge,
    }

    /// <summary>The sequence number of the next frame to hand on, every frame before it has arrived.</summary>
    public ushort NextToDeliver { get; private set; }

    /// <summary>True when a frame arrived since the last ack was taken.</summary>
    public bool AckPending { get; private set; }

    /// <summary>
    ///     Takes a frame whose sequence number has been read and whose resend obfuscation has been undone
    /// </summary>
    public Outcome Receive(ushort sequence, GamePacket packet)
    {
        var distance = (ushort)(sequence - NextToDeliver);
        if (distance is >= Window and < 0x8000)
        {
            return Outcome.OutsideWindow;
        }

        // Duplicates are acked again, the ack of the first one may have been lost
        AckPending = true;
        if (distance >= 0x8000 || _frames[Slot(sequence)] != null)
        {
            return Outcome.Duplicate;
        }

        _frames[Slot(sequence)] = packet;
        return Deliver() ? Outcome.Accepted : Outcome.TooLarge;
    }

    /// <summary>Takes the next complete message, in order.</summary>
    public bool TryDequeue(out GamePacket message) => _delivered.TryDequeue(out message);

    /// <summary>
    ///     The frames that arrived past the gap, as the big-endian sequence numbers the ack carries after the next
    ///     frame to hand on and the last one in order
    /// </summary>
    public byte[] TakeSelectiveAcks()
    {
        var selective = new List<ushort>();
        for (var distance = 1; distance < Window; distance++)
        {
            var sequence = (ushort)(NextToDeliver + distance);
            if (_frames[Slot(sequence)] != null)
            {
                selective.Add(sequence);
            }
        }

        var bytes = new byte[selective.Count * 2];
        for (var i = 0; i < selective.Count; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), selective[i]);
        }

        AckPending = false;
        return bytes;
    }

    private static int Slot(ushort sequence) => sequence % Window;

    private bool Deliver()
    {
        while (_frames[Slot(NextToDeliver)] is { } frame)
        {
            _frames[Slot(NextToDeliver)] = null;
            NextToDeliver++;

            if (!frame.Header.IsSplit && _splitFrames.Count == 0)
            {
                _delivered.Enqueue(frame);
                continue;
            }

            _splitFrames.Add(frame);
            _splitSize += frame.BytesRemaining;
            if (_splitSize > MaxMessageSize)
            {
                return false;
            }

            // The frame without the split bit is the last one of the message
            if (!frame.Header.IsSplit)
            {
                _delivered.Enqueue(Join(frame));
            }
        }

        return true;
    }

    private GamePacket Join(GamePacket last)
    {
        var combined = new byte[_splitSize];
        var destination = combined.AsSpan();
        foreach (var fragment in _splitFrames)
        {
            fragment.Peek(fragment.BytesRemaining).Span.CopyTo(destination);
            destination = destination[fragment.BytesRemaining..];
        }

        _splitFrames.Clear();
        _splitSize = 0;
        return new GamePacket(last.Header, combined, last.Received);
    }
}
