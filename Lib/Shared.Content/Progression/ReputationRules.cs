using System;
using System.Collections.Generic;

namespace Shared.Content.Progression;

/// <summary>A row of dbcharacter::FactionRelations, as far as reputation needs it.</summary>
public readonly record struct FactionAlliance(uint FactionA, uint FactionB, float Reputation, bool BothWays);

/// <summary>
///     The arithmetic of faction reputation.
/// </summary>
public static class ReputationRules
{
    /// <summary>
    ///     The factions that share in a change of <paramref name="changed"/> and by how much of it. A row hands on from
    ///     its faction A to its faction B, and the other way round only when it works both ways. A negative share is an
    ///     enemy: losing reputation with it raises the other one.
    /// </summary>
    public static IEnumerable<(uint Faction, float Factor)> Shares(uint changed, IEnumerable<FactionAlliance> alliances)
    {
        foreach (var alliance in alliances)
        {
            var other = alliance.FactionA == changed ? alliance.FactionB
                        : alliance.BothWays && alliance.FactionB == changed ? alliance.FactionA
                        : changed;

            if (other != changed && alliance.Reputation != 0)
            {
                yield return (other, alliance.Reputation);
            }
        }
    }

    /// <summary>
    ///     The whole points to add now. The fraction stays in <paramref name="carry"/> for the next time, a tenth of a
    ///     small change would otherwise round to nothing every time.
    /// </summary>
    public static int Whole(float amount, ref double carry)
    {
        var total = carry + amount;

        // The tenths of the table aren't exact in binary, without the nudge ten of them come to 0.9999
        var whole = (int)Math.Truncate(total + (Math.Sign(total) * 0.0001));
        carry = total - whole;
        return whole;
    }

    public static int Add(int standing, int points, int min, int max) => (int)Math.Clamp((long)standing + points, min, max);

    /// <summary>The reputation lost with a faction for killing one of its own. The live amounts aren't known.</summary>
    public static int KillPenalty(uint victimLevel) => (int)Math.Max(1, victimLevel / 3);
}
