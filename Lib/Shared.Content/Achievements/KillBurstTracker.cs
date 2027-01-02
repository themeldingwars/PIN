using System.Collections.Generic;

namespace Shared.Content.Achievements;

/// <summary>Notices seven kills within seven seconds, each burst counts once.</summary>
public sealed class KillBurstTracker
{
    private const int _kills = 7;
    private const ulong _windowMs = 7000;

    private readonly Queue<ulong> _times = new();

    public bool Kill(ulong now)
    {
        _times.Enqueue(now);

        while (now - _times.Peek() > _windowMs)
        {
            _times.Dequeue();
        }

        if (_times.Count < _kills)
        {
            return false;
        }

        _times.Clear();
        return true;
    }
}
