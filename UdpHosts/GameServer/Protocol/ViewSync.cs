using System.Collections.Generic;
using Aero.Gen;

namespace GameServer.Protocol;

/// <summary>
///     The views a client got a keyframe of, with the ref ids and send times it needs to keep them. The client asks for a
///     keyframe again once it heard nothing of a view for about 4 s, and only takes a checksum as a match while the view
///     has a ref id. Any thread may call it.
/// </summary>
public sealed class ViewSync
{
    /// <summary>
    ///     What the client puts into a keyframe request for a view it has no ref id of
    /// </summary>
    public const ushort NoRefId = 0xFFFF;

    // Live sent a view a checksum about every 2.3 s, the client gives up on one after about 4 s of silence
    private const long _checksumIntervalMs = 2000;

    private readonly object _lock = new();
    private readonly Dictionary<ulong, TrackedView> _views = [];
    private readonly Dictionary<ulong, ushort> _refIds = [];
    private readonly Dictionary<ushort, ulong> _wireIdsByRefId = [];

    // Freed ids are reused oldest first, the client warns when an id it still maps comes back for another view
    private readonly Queue<ushort> _freeRefIds = new();
    private ushort _nextRefId = 1;

    /// <summary>
    ///     Wire id of a view: the entity id with the view's typecode in the low byte, as in the GSS header
    /// </summary>
    public static ulong WireId(ulong entityId, byte typecode) => (entityId & 0xFFFFFFFFFFFFFF00ul) | typecode;

    /// <summary>
    ///     Remembers a view the client just got a keyframe of
    /// </summary>
    /// <returns>The view's ref id, or <see cref="NoRefId"/> once all ids are taken</returns>
    public ushort KeyframeSent(ulong entityId, byte typecode, IAeroViewInterface view, long nowMs)
    {
        var wireId = WireId(entityId, typecode);
        lock (_lock)
        {
            _views[wireId] = new TrackedView(entityId, typecode, view, nowMs);
            if (!_refIds.TryGetValue(wireId, out var refId))
            {
                refId = NextRefId();
                if (refId != NoRefId)
                {
                    _refIds[wireId] = refId;
                    _wireIdsByRefId[refId] = wireId;
                }
            }

            return refId;
        }
    }

    /// <summary>
    ///     Forgets a view the client was told to remove
    /// </summary>
    public void Removed(ulong entityId, byte typecode)
    {
        var wireId = WireId(entityId, typecode);
        lock (_lock)
        {
            _views.Remove(wireId);
            if (_refIds.Remove(wireId, out var refId))
            {
                _wireIdsByRefId.Remove(refId);
                _freeRefIds.Enqueue(refId);
            }
        }
    }

    /// <summary>
    ///     Gives a view the ref id it had back, unless another view got it in the meantime
    /// </summary>
    public void Reclaim(ulong entityId, byte typecode, ushort refId)
    {
        var wireId = WireId(entityId, typecode);
        lock (_lock)
        {
            if (_refIds.ContainsKey(wireId) || _wireIdsByRefId.ContainsKey(refId))
            {
                return;
            }

            var free = _freeRefIds.ToArray();
            _freeRefIds.Clear();
            foreach (var freeRefId in free)
            {
                if (freeRefId != refId)
                {
                    _freeRefIds.Enqueue(freeRefId);
                }
            }

            _refIds[wireId] = refId;
            _wireIdsByRefId[refId] = wireId;
        }
    }

    /// <summary>
    ///     Notes that something went out for the entity id and typecode, every GSS message counts for the client
    /// </summary>
    public void Sent(ulong entityId, byte typecode, long nowMs)
    {
        var wireId = WireId(entityId, typecode);
        lock (_lock)
        {
            if (_views.TryGetValue(wireId, out var view))
            {
                _views[wireId] = view with { LastSentMs = nowMs };
            }
        }
    }

    /// <summary>
    ///     Forgets every view, the client drops them when it leaves the zone. Ids keep counting up, so the client's old
    ///     mappings don't clash with new ones, and the dropped ones are only reused once the counter ran out.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (var refId in _refIds.Values)
            {
                _freeRefIds.Enqueue(refId);
            }

            _views.Clear();
            _refIds.Clear();
            _wireIdsByRefId.Clear();
        }
    }

    public bool TryGetRefId(ulong entityId, byte typecode, out ushort refId)
    {
        lock (_lock)
        {
            return _refIds.TryGetValue(WireId(entityId, typecode), out refId);
        }
    }

    /// <summary>
    ///     The view a ref id stands for
    /// </summary>
    public bool TryGetView(ushort refId, out ulong entityId, out byte typecode)
    {
        lock (_lock)
        {
            var found = _wireIdsByRefId.TryGetValue(refId, out var wireId);
            entityId = wireId & 0xFFFFFFFFFFFFFF00ul;
            typecode = (byte)wireId;
            return found;
        }
    }

    /// <summary>
    ///     The views nothing went out for in the checksum interval
    /// </summary>
    public List<TrackedView> Silent(long nowMs)
    {
        var silent = new List<TrackedView>();
        lock (_lock)
        {
            foreach (var view in _views.Values)
            {
                if (nowMs - view.LastSentMs >= _checksumIntervalMs)
                {
                    silent.Add(view);
                }
            }
        }

        return silent;
    }

    private ushort NextRefId()
    {
        if (_nextRefId < NoRefId)
        {
            return _nextRefId++;
        }

        return _freeRefIds.TryDequeue(out var refId) ? refId : NoRefId;
    }

    public readonly record struct TrackedView(ulong EntityId, byte Typecode, IAeroViewInterface View, long LastSentMs);
}
