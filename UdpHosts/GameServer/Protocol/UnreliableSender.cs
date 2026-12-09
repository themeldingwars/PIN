#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace GameServer.Protocol;

/// <summary>
///     Holds the frames of the unreliable GSS channel until the network tick sends them. The client drops every
///     unreliable frame that isn't newer than the last one it got, so the sequence numbers get written when the frames
///     go out, in the order they were sent from any thread.
/// </summary>
internal sealed class UnreliableSender
{
    private const int _sequenceOffset = GamePacketHeader.Size;

    private readonly object _lock = new();
    private List<Pending> _pending = [];
    private List<Pending> _sending = [];
    private ushort _nextSequence = 1;

    /// <summary>
    ///     Takes the frames of one message, the fragments of a split message stay consecutive
    /// </summary>
    /// <param name="wireId">The entity id with the typecode in its low byte, as in the GSS header</param>
    /// <param name="frames">The frames, without sequence numbers</param>
    public void Enqueue(ulong wireId, byte[][] frames)
    {
        lock (_lock)
        {
            foreach (var frame in frames)
            {
                _pending.Add(new Pending(wireId, frame));
            }
        }
    }

    /// <summary>
    ///     Forgets what's queued for a view, see <see cref="Channel.SendGssScopeOut" />
    /// </summary>
    public void Drop(ulong wireId)
    {
        lock (_lock)
        {
            _pending.RemoveAll(pending => pending.WireId == wireId);
        }
    }

    /// <summary>
    ///     Numbers and sends everything enqueued so far. Has to run on one thread only.
    /// </summary>
    public void Flush(Action<Memory<byte>> send)
    {
        lock (_lock)
        {
            (_pending, _sending) = (_sending, _pending);
        }

        foreach (var pending in _sending)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pending.Frame.AsSpan(_sequenceOffset), _nextSequence++);
            send(pending.Frame);
        }

        _sending.Clear();
    }

    private readonly record struct Pending(ulong WireId, byte[] Frame);
}
