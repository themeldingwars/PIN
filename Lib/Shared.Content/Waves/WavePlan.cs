using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shared.Content.Waves;

/// <summary>
///     When and in which groups an encounter's attackers come, in roles of the creature pool where it runs. Lives in
///     <c>wave-plans/&lt;family&gt;.json</c>, the thumper's plan is <c>thumper</c>.
/// </summary>
public sealed record WavePlan : ContentEntry
{
    public required string Id { get; init; }

    /// <summary>Seconds after the encounter starts until the first group.</summary>
    public float FirstSeconds { get; init; } = 6;

    /// <summary>Seconds between two groups.</summary>
    public float IntervalSeconds { get; init; } = 30;

    /// <summary>How many seconds a gap may be longer or shorter, the 1.6 replays had 30 s give or take 5.</summary>
    public float IntervalJitterSeconds { get; init; } = 5;

    /// <summary>How far from the target a group spawns, in meters.</summary>
    public NumberRange Distance { get; init; } = new(70, 100);

    /// <summary>A group comes from the last of these whose time has come.</summary>
    public required IReadOnlyList<WaveStage> Stages { get; init; }

    /// <summary>
    ///     No new group while this many of the attackers are alive, times the thumper's scale above 1. 0 means no limit.
    ///     Keeps an undefended thumper from piling up every group, the boss group comes anyway.
    /// </summary>
    public uint MaxAlive { get; init; } = 24;

    /// <summary>One extra group of bigger enemies, none when left out or when the pool lacks one of its roles.</summary>
    public WaveBoss? Boss { get; init; }

    [JsonIgnore]
    public override string Key => Id;
}

public sealed record WaveStage
{
    /// <summary>Seconds into the encounter from when on this one counts.</summary>
    public float FromSeconds { get; init; }

    /// <summary>Only every n-th group, counted from the first, e.g. 3 for every third.</summary>
    public uint Every { get; init; } = 1;

    /// <summary>One of these comes, by weight, out of those the pool has every role for.</summary>
    public required IReadOnlyList<WaveGroup> Groups { get; init; }
}

public sealed record WaveGroup
{
    public uint Weight { get; init; } = 1;

    /// <summary>One creature of each role, e.g. <c>["basic", "extra", "extra"]</c> for a batch and two extras.</summary>
    public required IReadOnlyList<string> Roles { get; init; }
}

public sealed record WaveBoss
{
    /// <summary>Seconds into the encounter when it comes, each encounter rolls its own moment in the range.</summary>
    public NumberRange AtSeconds { get; init; } = new(180, 225);

    /// <summary>One creature of each role, e.g. <c>["basic", "extra", "boss"]</c>.</summary>
    public required IReadOnlyList<string> Roles { get; init; }
}
