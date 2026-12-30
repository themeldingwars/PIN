using GameServer.Entities;
using GameServer.Entities.Character;

namespace GameServer.Systems.Encounters;

/// <summary>
///     One stage of a <see cref="Mission" />. Only the current stage gets ticks and interactions, and the delayed steps
///     it scheduled are dropped once the mission moves on.
/// </summary>
public abstract class MissionStage
{
    protected MissionStage(string name)
    {
        Name = name;
    }

    /// <summary>What the <c>encounter</c> command calls it.</summary>
    public string Name { get; }

    public Mission Mission { get; private set; }

    public virtual void Enter()
    {
    }

    public virtual void Tick()
    {
    }

    public virtual void Exit()
    {
    }

    /// <summary>
    ///     Finishes the stage at once and moves the mission on, for <see cref="Mission.JumpTo" />. False when the stage
    ///     can't be skipped.
    /// </summary>
    public virtual bool Skip() => false;

    public virtual void OnInteraction(CharacterEntity player, BaseEntity target)
    {
    }

    /// <summary>Where the stage stands, for the <c>encounter</c> command.</summary>
    public virtual string Describe() => string.Empty;

    internal void Attach(Mission mission)
    {
        Mission = mission;
    }
}
