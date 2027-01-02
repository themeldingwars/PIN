using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Content.Achievements;

/// <summary>
///     A character's counters and completed achievements, and which of them changed since the last save.
/// </summary>
public sealed class AchievementProgress
{
    private readonly Dictionary<string, uint> _counters = [];
    private readonly Dictionary<uint, uint> _completed = [];
    private readonly HashSet<string> _changedCounters = [];
    private readonly HashSet<uint> _newlyCompleted = [];

    /// <summary>The completed achievements and when, in seconds since 1970.</summary>
    public IReadOnlyDictionary<uint, uint> Completed => _completed;

    public bool HasChanges => _changedCounters.Count > 0 || _newlyCompleted.Count > 0;

    public uint Get(string counter) => _counters.GetValueOrDefault(counter);

    /// <summary>Adds saved progress, without marking it as changed.</summary>
    public void Load(IEnumerable<(uint Id, uint Time)> completed, IEnumerable<(string Counter, uint Value)> counters)
    {
        foreach (var (id, time) in completed)
        {
            _completed[id] = time;
        }

        foreach (var (counter, value) in counters)
        {
            _counters[counter] = Math.Max(value, Get(counter));
        }
    }

    /// <summary>Counts something done.</summary>
    /// <returns>The achievements this completed.</returns>
    public IReadOnlyList<uint> Add(string counter, uint now, uint amount = 1)
    {
        return Raise(counter, (uint)Math.Min((ulong)Get(counter) + amount, uint.MaxValue), now);
    }

    /// <summary>Raises a counter that holds a highest value, e.g. a level.</summary>
    /// <returns>The achievements this completed.</returns>
    public IReadOnlyList<uint> Raise(string counter, uint value, uint now)
    {
        // Counters nothing reads aren't worth keeping
        var reading = AchievementCatalog.Reading(counter).ToList();

        if (reading.Count == 0 || value <= Get(counter))
        {
            return [];
        }

        _counters[counter] = value;
        _changedCounters.Add(counter);

        var completed = new List<uint>();

        foreach (var def in reading)
        {
            if (!_completed.ContainsKey(def.Id) && def.Needs.All(need => Get(need.Counter) >= need.Target))
            {
                _completed[def.Id] = now;
                _newlyCompleted.Add(def.Id);
                completed.Add(def.Id);
            }
        }

        return completed;
    }

    /// <summary>What changed since the last call, to be saved.</summary>
    public (List<(uint Id, uint Time)> Completed, List<(string Counter, uint Value)> Counters) TakeChanges()
    {
        var changes = (_newlyCompleted.Select(id => (id, _completed[id])).ToList(), _changedCounters.Select(c => (c, _counters[c])).ToList());
        _newlyCompleted.Clear();
        _changedCounters.Clear();
        return changes;
    }

    /// <summary>Marks changes as unsaved again.</summary>
    public void PutBack(IEnumerable<(uint Id, uint Time)> completed, IEnumerable<(string Counter, uint Value)> counters)
    {
        _newlyCompleted.UnionWith(completed.Select(c => c.Id));
        _changedCounters.UnionWith(counters.Select(c => c.Counter));
    }
}
