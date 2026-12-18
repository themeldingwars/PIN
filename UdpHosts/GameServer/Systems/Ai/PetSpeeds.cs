#nullable enable
using System;

namespace GameServer.Systems.Ai;

/// <summary>
///     The speeds a pet's model is animated for (the walk_speed / run_speed / sprint_speed of its .anmd), so its legs
///     match how fast it goes: a Rageclaw walks at 3 m/s and only rolls at its 5.5 m/s run.
/// </summary>
/// <param name="Walk">Walking speed.</param>
/// <param name="Run">Running speed.</param>
/// <param name="Sprint">Sprinting speed.</param>
public readonly record struct PetSpeeds(float Walk, float Run, float Sprint)
{
    /// <summary>For a model without speeds in its anim metadata: a calm walk and the NPC's own run.</summary>
    public static readonly PetSpeeds Fallback = new(2f, 6f, 8f);

    // Catch-up pace: the 1962 pets closed gaps beyond 15 m at about 9-10 m/s, faster than any pet's sprint animation.
    private const float _minCatchUp = 9f;
    private const float _maxCatchUp = 12f;

    /// <summary>Sorts out anim metadata that has the gaits in the wrong order or missing (some sprint slower than they run).</summary>
    /// <param name="walk">walk_speed, or 0 when missing.</param>
    /// <param name="run">run_speed, or 0 when missing.</param>
    /// <param name="sprint">sprint_speed, or 0 when missing.</param>
    /// <returns>Usable speeds.</returns>
    public static PetSpeeds From(float walk, float run, float sprint)
    {
        walk = walk is >= 0.8f and <= 4f ? walk : Fallback.Walk;
        run = run > walk * 1.3f ? run : MathF.Max(Fallback.Run, walk * 2f);
        sprint = sprint > run ? sprint : run * 1.2f;
        return new PetSpeeds(walk, run, sprint);
    }

    /// <summary>The speed for a gait. Sprinting is also fast enough to catch an owner who moves faster.</summary>
    /// <param name="gait">The pet's gait.</param>
    /// <param name="ownerSpeed">The owner's horizontal speed.</param>
    /// <returns>The speed to move at.</returns>
    public float For(PetGait gait, float ownerSpeed)
    {
        return gait switch
        {
            PetGait.Walk => Walk,
            PetGait.Run => Run,
            _ => MathF.Min(_maxCatchUp, MathF.Max(MathF.Max(Sprint, _minCatchUp), ownerSpeed * 1.15f)),
        };
    }
}
