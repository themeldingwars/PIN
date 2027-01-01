using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shared.Content.Spawns;

/// <summary>NPCs that spawn together, e.g. a herd, and count as dead once all of them are.</summary>
public sealed record SpawnGroup
{
    public uint Weight { get; init; } = 1;

    /// <summary>A herd when left out.</summary>
    public GroupStyle Style { get; init; } = GroupStyle.Herd;

    /// <summary>
    ///     How far the members spread around their home in meters, where they spawn and wander. Overrides the style's
    ///     default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? Spread { get; init; }

    /// <summary>How far a member chases someone from its home before it walks back, in meters. Overrides the style's default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? LeashDistance { get; init; }

    /// <summary>
    ///     How close in meters a member has to be to one that gets hit to join the fight, 0 for none. Overrides the style's
    ///     default.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? AssistDistance { get; init; }

    /// <summary>Whether the members attack whoever they're hostile to on sight, or only fight back. Overrides the style's default.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AttacksOnSight { get; init; }

    public required IReadOnlyList<SpawnMember> Members { get; init; }
}
