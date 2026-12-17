using System;
using System.Collections.Generic;
using System.Linq;
using AeroMessages.GSS.Character;

namespace GameServer.Systems.Aptitude.Cooldowns;

public sealed class CooldownSet
{
    private readonly Dictionary<uint, CooldownEntry> _local = new();
    private readonly Dictionary<uint, CooldownEntry> _category = new();
    private readonly object _lock = new();
    private CooldownEntry _global = new();

    public static uint ChargeWindow(uint duration, int precool) => (uint)(Math.Max(precool, 1) - 1) * duration;

    public void InflictLocal(uint abilityId, uint now, uint duration, int precool, byte flags, float scale)
    {
        if (abilityId == 0 || duration == 0)
        {
            return;
        }

        lock (_lock)
        {
            _local[abilityId] = Combine(_local.GetValueOrDefault(abilityId), now, duration, precool, flags, scale);
        }
    }

    public void InflictCategory(uint category, uint now, uint duration, int precool, byte flags, float scale)
    {
        if (category == 0 || duration == 0)
        {
            return;
        }

        lock (_lock)
        {
            _category[category] = Combine(_category.GetValueOrDefault(category), now, duration, precool, flags, scale);
        }
    }

    public void InflictGlobal(uint now, uint duration)
    {
        if (duration == 0)
        {
            return;
        }

        lock (_lock)
        {
            _global = new CooldownEntry { Start = now, Ready = now + duration, Duration = duration };
        }
    }

    public bool IsLocalReady(uint abilityId, uint now)
    {
        lock (_lock)
        {
            return !(_local.TryGetValue(abilityId, out var entry) && entry.IsRunning(now));
        }
    }

    public bool IsCategoryReady(uint category, uint now)
    {
        lock (_lock)
        {
            return !(_category.TryGetValue(category, out var entry) && entry.IsRunning(now));
        }
    }

    public bool IsGlobalReady(uint now)
    {
        lock (_lock)
        {
            return !_global.IsRunning(now);
        }
    }

    public int Charges(uint abilityId, uint now, int precool)
    {
        var max = Math.Max(precool, 1);
        lock (_lock)
        {
            if (!_local.TryGetValue(abilityId, out var entry) || entry.Duration == 0)
            {
                return max;
            }

            var behind = ShardTime.Diff(entry.Ready + entry.Window, now);
            return behind <= 0 ? max : Math.Max(0, max - (int)Math.Ceiling(behind / (double)entry.Duration));
        }
    }

    public bool Reset(CooldownScope scope, uint id, Func<uint, bool> isMainSlotAbility)
    {
        bool changed;
        lock (_lock)
        {
            changed = scope switch
            {
                CooldownScope.All => RemoveWhere(_local, _ => true) | RemoveWhere(_category, _ => true),
                CooldownScope.MainSlots => RemoveWhere(_local, pair => (pair.Value.Flags & CooldownFlags.MainSlot) != 0 || isMainSlotAbility(pair.Key))
                                           | RemoveWhere(_category, pair => (pair.Value.Flags & CooldownFlags.MainSlot) != 0),
                CooldownScope.Category => RemoveWhere(_category, pair => pair.Key == id),
                CooldownScope.Ability => RemoveWhere(_local, pair => pair.Key == id),
                _ => false,
            };
        }

        return changed;
    }

    public int Clear()
    {
        lock (_lock)
        {
            var count = _local.Count + _category.Count + (_global.Ready != 0 ? 1 : 0);
            _local.Clear();
            _category.Clear();
            _global = new CooldownEntry();
            return count;
        }
    }

    public bool Reduce(CooldownScope scope, uint id, uint amountMs, uint now, Func<uint, bool> isMainSlotAbility)
    {
        if (amountMs == 0)
        {
            return false;
        }

        var changed = false;
        lock (_lock)
        {
            foreach (var (key, entry) in Targets(scope, id, isMainSlotAbility))
            {
                if (entry.IsSpent(now))
                {
                    continue;
                }

                var ready = entry.Ready - amountMs;
                var floor = now - entry.Window;
                entry.Ready = ShardTime.Max(ready, floor);
                changed = true;
            }
        }

        return changed;
    }

    public AbilityCooldownsData Snapshot(uint now)
    {
        lock (_lock)
        {
            Prune(_local, now);
            Prune(_category, now);
            return new AbilityCooldownsData
            {
                ActiveCooldowns_Group1 = _local.Select(pair => ToMessage(pair.Key, pair.Value)).ToArray(),
                ActiveCooldowns_Group2 = _category.Select(pair => ToMessage(pair.Key, pair.Value)).ToArray(),
                GlobalCooldown_Activated_Time = _global.Duration == 0 ? now : _global.Start,
                GlobalCooldown_ReadyAgain_Time = _global.Duration == 0 ? now : _global.Ready,
                GlobalCooldown_Flags = _global.Flags,
            };
        }
    }

    public string Describe(uint now)
    {
        lock (_lock)
        {
            var parts = _local.Where(pair => !pair.Value.IsSpent(now)).Select(pair => Format("L", pair.Key, pair.Value, now))
                .Concat(_category.Where(pair => !pair.Value.IsSpent(now)).Select(pair => Format("C", pair.Key, pair.Value, now)))
                .ToList();
            if (_global.IsRunning(now))
            {
                parts.Add($"G {Remaining(_global.Ready, now)}/{_global.Duration}ms");
            }

            return parts.Count == 0 ? "none" : string.Join(", ", parts);
        }
    }

    public uint LocalReady(uint abilityId)
    {
        lock (_lock)
        {
            return _local.TryGetValue(abilityId, out var entry) ? entry.Ready : 0;
        }
    }

    public uint CategoryReady(uint category)
    {
        lock (_lock)
        {
            return _category.TryGetValue(category, out var entry) ? entry.Ready : 0;
        }
    }

    private static CooldownEntry Combine(CooldownEntry existing, uint now, uint duration, int precool, byte flags, float scale)
    {
        var window = ChargeWindow(duration, precool);
        var floor = now - window;
        var start = existing != null && ShardTime.Before(existing.Ready, now) ? existing.Ready : now;
        if (existing == null || ShardTime.Before(start, floor))
        {
            start = floor;
        }

        var ready = start + (uint)MathF.Round(duration * scale);
        if (existing != null && ShardTime.After(existing.Ready, ready))
        {
            ready = existing.Ready;
        }

        return new CooldownEntry
        {
            Start = start,
            Ready = ready,
            Flags = (byte)((existing?.Flags ?? 0) | flags),
            Duration = duration,
            Window = Math.Max(existing?.Window ?? 0, window),
        };
    }

    private static string Format(string kind, uint id, CooldownEntry entry, uint now)
    {
        var text = $"{kind}{id} {Remaining(entry.Ready, now)}/{entry.Duration}ms f{entry.Flags}";
        return entry.Window != 0 ? $"{text} w{entry.Window}" : text;
    }

    private static int Remaining(uint ready, uint now) => Math.Max(0, ShardTime.Diff(ready, now));

    private static ActiveCooldown ToMessage(uint id, CooldownEntry entry)
    {
        return new ActiveCooldown
        {
            AbilityId = id,
            Activated_Time = entry.Start,
            ReadyAgain_Time = entry.Ready,
            Flags = entry.Flags,
            Unk = 0,
        };
    }

    private static void Prune(Dictionary<uint, CooldownEntry> entries, uint now)
    {
        foreach (var key in entries.Where(pair => pair.Value.IsSpent(now)).Select(pair => pair.Key).ToList())
        {
            entries.Remove(key);
        }
    }

    private static bool RemoveWhere(Dictionary<uint, CooldownEntry> entries, Func<KeyValuePair<uint, CooldownEntry>, bool> predicate)
    {
        var keys = entries.Where(pair => !pair.Value.PreventReset && predicate(pair)).Select(pair => pair.Key).ToList();
        foreach (var key in keys)
        {
            entries.Remove(key);
        }

        return keys.Count > 0;
    }

    private IEnumerable<(uint Key, CooldownEntry Entry)> Targets(CooldownScope scope, uint id, Func<uint, bool> isMainSlotAbility)
    {
        return scope switch
        {
            CooldownScope.All => _local.Concat(_category).Select(pair => (pair.Key, pair.Value)).ToList(),
            CooldownScope.MainSlots => _local.Where(pair => (pair.Value.Flags & CooldownFlags.MainSlot) != 0 || isMainSlotAbility(pair.Key))
                .Concat(_category.Where(pair => (pair.Value.Flags & CooldownFlags.MainSlot) != 0))
                .Select(pair => (pair.Key, pair.Value)).ToList(),
            CooldownScope.Category => _category.Where(pair => pair.Key == id).Select(pair => (pair.Key, pair.Value)).ToList(),
            CooldownScope.Ability => _local.Where(pair => pair.Key == id).Select(pair => (pair.Key, pair.Value)).ToList(),
            _ => [],
        };
    }
}
