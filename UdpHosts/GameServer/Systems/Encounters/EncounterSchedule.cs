using System;
using System.Collections.Generic;
using System.Linq;

namespace GameServer.Systems.Encounters;

/// <summary>
///     Delayed steps of an encounter that moves through stages. A step belongs to the stage it was scheduled in and is
///     dropped once the encounter moves on, so a late step never acts on a stage that's over. Steps across stages, e.g.
///     fading out a HUD line, only go with <see cref="Clear" />.
/// </summary>
public sealed class EncounterSchedule
{
    private const int AnyStage = -1;

    private readonly List<(ulong At, int Stage, Action Action)> _steps = [];
    private int _stage;
    private int _cleared;

    public ulong Now { get; private set; }

    public void Later(ulong delayMs, Action action, bool acrossStages = false)
    {
        _steps.Add((Now + delayMs, acrossStages ? AnyStage : _stage, action));
    }

    /// <summary>Drops the steps of the current stage.</summary>
    public void NextStage()
    {
        _stage++;
        _steps.RemoveAll(step => step.Stage != AnyStage);
    }

    /// <summary>Drops every step, also those across stages.</summary>
    public void Clear()
    {
        _steps.Clear();
        _stage++;
        _cleared++;
    }

    public void Run(ulong now)
    {
        Now = now;
        var due = _steps.Where(step => step.At <= now).ToList();
        if (due.Count == 0)
        {
            return;
        }

        _steps.RemoveAll(step => step.At <= now);

        // A step can move on or clear, which drops the rest of this tick's steps the same way
        var cleared = _cleared;
        foreach (var (_, stage, action) in due)
        {
            if (_cleared != cleared)
            {
                break;
            }

            if (stage == AnyStage || stage == _stage)
            {
                action();
            }
        }
    }
}
