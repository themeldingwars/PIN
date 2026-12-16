using System;

namespace GameServer.Systems.WeaponSim;

public sealed class ClientWeaponModel
{
    private const uint _reloadFireDelayMs = 50;

    private readonly ClientModeModel[] _modes = [new(), new()];
    private uint _altFrom;
    private uint _altTo;

    public uint WeaponId { get; set; }

    public bool Linked { get; set; }

    public bool HasAlt { get; set; }

    public ClientModeModel Mode(byte mode) => _modes[mode];

    public byte ModeAt(uint time)
    {
        return HasAlt && _altFrom != _altTo && unchecked(_altTo - _altFrom) > unchecked(time - _altFrom) ? (byte)1 : (byte)0;
    }

    public void Configure(byte mode, uint penaltyMs, uint burstDurationMs, uint reloadMs, bool tap)
    {
        var m = _modes[mode];
        m.Tap = tap;
        m.PenaltyMs = penaltyMs;
        m.BurstDurationMs = burstDurationMs;
        m.ReloadMs = reloadMs;
    }

    public void Press(uint time)
    {
        var mode = ModeAt(time);
        var m = _modes[mode];
        var other = Linked && HasAlt ? _modes[1 - mode] : null;
        if (other != null)
        {
            m.NextBurst = other.NextBurst;
            m.HasNextBurst |= other.HasNextBurst;
        }

        if (m.Tap)
        {
            if (!m.HasNextBurst || unchecked((int)(m.NextBurst - time)) < 0)
            {
                m.NextBurst = time;
                m.WindowStart = time;
                m.WindowEnd = time + 1;
            }

            m.GridOrigin = m.WindowStart;
            m.HasNextBurst = true;
            if (other != null)
            {
                other.NextBurst = m.NextBurst;
                other.HasNextBurst = true;
            }

            return;
        }

        time = AfterReloadLockout(m, time);
        if (Linked)
        {
            time = AfterReloadLockout(_modes[0], time);
        }

        if (!m.WindowContains(time))
        {
            if (!m.HasNextBurst || unchecked((int)(time - m.NextBurst)) >= 0)
            {
                m.NextBurst = time;
                m.WindowStart = time;
            }
            else
            {
                m.WindowStart = m.NextBurst;
            }

            m.GridOrigin = m.WindowStart;
        }

        m.Pressed = true;
        m.WindowEnd = unchecked(m.WindowStart - 1);
        m.HasNextBurst = true;
        if (other != null)
        {
            other.NextBurst = m.NextBurst;
            other.HasNextBurst = true;
        }
    }

    public void Release(uint time)
    {
        foreach (var m in _modes)
        {
            if (!m.Pressed)
            {
                continue;
            }

            m.WindowEnd = time;
            if (unchecked((int)(time - m.WindowStart)) < 0)
            {
                m.WindowStart = time;
            }

            m.Pressed = false;
        }
    }

    public void SelectMode(byte mode, uint time)
    {
        if (!HasAlt || mode == ModeAt(time))
        {
            return;
        }

        if (mode == 1)
        {
            _altFrom = time;
            _altTo = unchecked(time - 1);
        }
        else
        {
            _altTo = time;
        }

        Release(time);
    }

    public bool TryGetDueBurst(uint limit, out byte mode, out uint time)
    {
        mode = ModeAt(limit);
        var m = _modes[mode];
        time = m.NextBurst;
        if (!m.HasNextBurst || unchecked((int)(time - limit)) > 0 || !m.WindowContains(time) || ModeAt(time) != mode)
        {
            return false;
        }

        var reload = ReloadOwner(mode);
        return !reload.Reloading || unchecked((int)(time - reload.ReloadStart)) < 0;
    }

    public void CommitBurst(byte mode, uint time, uint periodMs)
    {
        var m = _modes[mode];
        var period = Math.Max(1u, periodMs);
        m.LastBurst = time;
        m.HasFired = true;
        m.NextBurst = time + period - (unchecked(time - m.GridOrigin) % period);
        if (Linked && HasAlt)
        {
            var other = _modes[1 - mode];
            other.NextBurst = m.NextBurst;
            if (unchecked((int)(time - other.LastBurst)) > 0)
            {
                other.LastBurst = time;
            }
        }
    }

    public void MissBurst(byte mode, uint time, uint periodMs)
    {
        var m = _modes[mode];
        var period = Math.Max(1u, periodMs);
        m.HasFired = true;
        m.NextBurst = time + period - (unchecked(time - m.GridOrigin) % period);
        if (Linked && HasAlt)
        {
            _modes[1 - mode].NextBurst = m.NextBurst;
        }
    }

    public void SkipBurst(byte mode, uint now)
    {
        var m = _modes[mode];
        if (m.HasNextBurst && unchecked((int)(m.NextBurst - now)) <= 0)
        {
            m.NextBurst = now + 1;
        }
    }

    public bool TryStartReload(uint time, out uint start, out uint end)
    {
        var target = ReloadOwner(ModeAt(time));
        start = end = 0;
        if (target.ReloadStart != target.ReloadEnd && unchecked(time - target.ReloadStart) < unchecked(target.ReloadEnd - target.ReloadStart))
        {
            return false;
        }

        Release(time);
        start = time;
        if (target.HasFired)
        {
            var last = Linked && HasAlt && unchecked((int)(_modes[1].LastBurst - _modes[0].LastBurst)) > 0 ? _modes[1].LastBurst : target.LastBurst;
            var penaltyEnd = last + target.PenaltyMs + target.BurstDurationMs;
            if (unchecked((int)(penaltyEnd - time)) > 0)
            {
                start = penaltyEnd;
            }
        }

        end = start + target.ReloadMs;
        target.ReloadRequest = time;
        target.ReloadStart = start;
        target.ReloadEnd = end;
        target.Reloading = true;
        return true;
    }

    public void CancelReload(uint time)
    {
        var target = ReloadOwner(ModeAt(time));
        if (!target.Reloading || unchecked(time - target.ReloadStart) >= unchecked(target.ReloadEnd - target.ReloadStart))
        {
            return;
        }

        target.ReloadEnd = unchecked((int)(target.ReloadStart - time)) < 0 ? time : target.ReloadStart;
    }

    public bool TryCompleteReload(uint now, out uint end)
    {
        end = 0;
        foreach (var m in _modes)
        {
            if (!m.Reloading || unchecked((int)(now - (m.ReloadEnd - 1))) < 0)
            {
                continue;
            }

            m.Reloading = false;
            end = m.ReloadEnd;
            var ready = m.ReloadEnd + _reloadFireDelayMs;
            foreach (var x in _modes)
            {
                if (x.HasNextBurst && unchecked((int)(x.NextBurst - ready)) < 0)
                {
                    x.NextBurst = ready;
                }
            }

            return true;
        }

        return false;
    }

    public bool IsReloading(uint time)
    {
        var target = ReloadOwner(ModeAt(time));
        return target.Reloading;
    }

    private ClientModeModel ReloadOwner(byte mode) => Linked ? _modes[0] : _modes[mode];

    private uint AfterReloadLockout(ClientModeModel m, uint time)
    {
        var lockoutEnd = m.ReloadEnd + _reloadFireDelayMs;
        return m.ReloadRequest != lockoutEnd && unchecked(time - m.ReloadRequest) < unchecked(lockoutEnd - m.ReloadRequest) ? lockoutEnd : time;
    }

    public sealed class ClientModeModel
    {
        public uint WindowStart;
        public uint WindowEnd;
        public bool Pressed;
        public uint NextBurst;
        public bool HasNextBurst;
        public uint GridOrigin;
        public uint LastBurst;
        public bool HasFired;
        public uint ReloadRequest;
        public uint ReloadStart;
        public uint ReloadEnd;
        public bool Reloading;
        public uint PenaltyMs;
        public uint BurstDurationMs;
        public uint ReloadMs;
        public bool Tap;

        public bool WindowContains(uint time) => WindowStart != WindowEnd && unchecked(WindowEnd - WindowStart) > unchecked(time - WindowStart);
    }
}
