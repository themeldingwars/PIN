using Shared.Content.Spawns;

namespace GameServer.Systems.Ai;

/// <summary>How a spawned group behaves: the defaults of its style, with what the spawn table overrides.</summary>
public sealed record GroupRules
{
    private static readonly GroupRules _herd = Defaults(GroupStyle.Herd);
    private static readonly GroupRules _solo = Defaults(GroupStyle.Solo);

    public required GroupStyle Style { get; init; }

    /// <summary>How far the members spawn and wander from their home, in meters.</summary>
    public required float Spread { get; init; }

    /// <summary>
    ///     A member chasing someone this far from its home gives up once nobody has hit it for a few seconds and walks back,
    ///     until it's within <see cref="Spread"/> of its home or gets hit again.
    /// </summary>
    public required float LeashDistance { get; init; }

    /// <summary>
    ///     Members this close to one that gets hit join the fight, after a moment. The rest of the group stays calm, in the
    ///     1962 replays a herd joined from about 30 m, members 60 m away kept grazing.
    /// </summary>
    public required float AssistDistance { get; init; }

    /// <summary>
    ///     Whether members attack whoever they're hostile to when they see them, or only fight back. A herd fights back, its
    ///     Herdmaster is Gaea and hates the Accord, but New Eden's herds ignored players until attacked.
    /// </summary>
    public required bool AttacksOnSight { get; init; }

    /// <summary>A herd's members share the group's home, a solo member's home is where it spawned.</summary>
    public bool SharesHome => Style == GroupStyle.Herd;

    /// <summary>The defaults of a style, for NPCs that group up without a spawn table, e.g. around one that calls for help.</summary>
    public static GroupRules Default(GroupStyle style) => style == GroupStyle.Solo ? _solo : _herd;

    private static GroupRules Defaults(GroupStyle style) => new()
    {
        Style = style,
        Spread = GroupStyleDefaults.Spread(style),
        LeashDistance = GroupStyleDefaults.LeashDistance(style),
        AssistDistance = GroupStyleDefaults.AssistDistance(style),
        AttacksOnSight = GroupStyleDefaults.AttacksOnSight(style),
    };

    public static GroupRules For(SpawnGroup group)
    {
        var defaults = Default(group.Style);
        return defaults with
        {
            Spread = group.Spread ?? defaults.Spread,
            LeashDistance = group.LeashDistance ?? defaults.LeashDistance,
            AssistDistance = group.AssistDistance ?? defaults.AssistDistance,
            AttacksOnSight = group.AttacksOnSight ?? defaults.AttacksOnSight,
        };
    }
}
