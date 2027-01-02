using System.Collections.Generic;

namespace Shared.Content.Movement;

/// <summary>A landing at <paramref name="Speed" /> meters a second or faster takes this share of the maximum health.</summary>
/// <param name="Speed">The downward speed the tier starts at.</param>
/// <param name="HealthShare">The share of the maximum health, above 1 for a landing that kills.</param>
public readonly record struct FallDamageTier(float Speed, float HealthShare)
{
    /// <summary>The share a landing at this speed takes, that of the highest tier it reaches, 0 below all of them.</summary>
    /// <param name="tiers">The tiers, from the slowest to the fastest.</param>
    /// <param name="speed">The downward speed at the landing.</param>
    /// <returns>The share of the maximum health.</returns>
    public static float ShareAt(IReadOnlyList<FallDamageTier> tiers, float speed)
    {
        var share = 0f;
        foreach (var tier in tiers)
        {
            if (speed >= tier.Speed)
            {
                share = tier.HealthShare;
            }
        }

        return share;
    }
}
