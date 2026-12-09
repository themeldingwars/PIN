#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace GameServer.Protocol;

/// <summary>
///     Holds the frames of the unreliable GSS channel until the network tick sends them. The client drops every
///     unreliable frame that isn't newer than the last one it got, so the sequence numbers get written when the frames
///     go out, in the order they were sent from any thread. The routed entries of a tick go out after the other frames,
///     in routed multiple messages that are as full as a frame allows, the way live sent them.
/// </summary>
internal sealed class UnreliableSender(ChannelType channel, int maxMessageSize)
{
    /// <summary>
    ///     The entity id and message id in front of a routed multiple message, the entity id is 0
    /// </summary>
    public const int RoutedHeaderSize = 9;

    private const byte _routedMultipleMessageId = 8;
    private const int _sequenceOffset = GamePacketHeader.Size;
    private const int _payloadOffset = _sequenceOffset + 2;

    private readonly object _lock = new();
    private List<Pending> _pendingFrames = [];
    private List<Pending> _pendingEntries = [];
    private List<Pending> _sendingFrames = [];
    private List<Pending> _sendingEntries = [];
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
                _pendingFrames.Add(new Pending(wireId, frame));
            }
        }
    }

    /// <summary>
    ///     Takes one entry of a routed multiple message: its size, the view's ref id or 0xFFFF and the entity id, the
    ///     message id and the message. It has to fit into a routed multiple message on its own.
    /// </summary>
    /// <param name="wireId">The entity id with the typecode in its low byte, as in the GSS header</param>
    /// <param name="entry">The entry</param>
    public void EnqueueRouted(ulong wireId, byte[] entry)
    {
        lock (_lock)
        {
            _pendingEntries.Add(new Pending(wireId, entry));
        }
    }

    /// <summary>
    ///     Forgets what's queued for a view, see <see cref="Channel.SendGssScopeOut" />
    /// </summary>
    public void Drop(ulong wireId)
    {
        lock (_lock)
        {
            _pendingFrames.RemoveAll(pending => pending.WireId == wireId);
            _pendingEntries.RemoveAll(pending => pending.WireId == wireId);
        }
    }

    /// <summary>
    ///     Numbers and sends everything enqueued so far. Has to run on one thread only.
    /// </summary>
    public void Flush(Action<Memory<byte>> send)
    {
        lock (_lock)
        {
            (_pendingFrames, _sendingFrames) = (_sendingFrames, _pendingFrames);
            (_pendingEntries, _sendingEntries) = (_sendingEntries, _pendingEntries);
        }

        foreach (var pending in _sendingFrames)
        {
            Send(pending.Data, send);
        }

        var routed = new List<byte[]>();
        var routedSize = RoutedHeaderSize;
        foreach (var pending in _sendingEntries)
        {
            if (routedSize + pending.Data.Length > maxMessageSize)
            {
                Send(RoutedFrame(routed, routedSize), send);
                routed.Clear();
                routedSize = RoutedHeaderSize;
            }

            routed.Add(pending.Data);
            routedSize += pending.Data.Length;
        }

        if (routed.Count > 0)
        {
            Send(RoutedFrame(routed, routedSize), send);
        }

        _sendingFrames.Clear();
        _sendingEntries.Clear();
    }

    private byte[] RoutedFrame(List<byte[]> entries, int size)
    {
        var frame = new byte[_payloadOffset + size];
        new GamePacketHeader(channel, 0, false, (ushort)frame.Length).Write(frame);
        frame[_payloadOffset + RoutedHeaderSize - 1] = _routedMultipleMessageId;

        var offset = _payloadOffset + RoutedHeaderSize;
        foreach (var entry in entries)
        {
            entry.CopyTo(frame, offset);
            offset += entry.Length;
        }

        return frame;
    }

    private void Send(byte[] frame, Action<Memory<byte>> send)
    {
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(_sequenceOffset), _nextSequence++);
        send(frame);
    }

    private readonly record struct Pending(ulong WireId, byte[] Data);
}
