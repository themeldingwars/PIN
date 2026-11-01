using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shared.Content.Waves;

/// <summary>
///     The creatures that attack in an area, by role, e.g. Centauri Ticks as <c>basic</c> and a Shield Crawler as
///     <c>heavy</c>. Lives in <c>creature-pools/&lt;family&gt;.json</c>, a region or the zone names it.
/// </summary>
public sealed record CreaturePool : ContentEntry
{
    public required string Id { get; init; }

    /// <summary>What a wave plan's roles pick from. A role the pool leaves out skips the groups that need it.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<PoolCreature>> Roles { get; init; }

    /// <summary>How far from their target they come out, in meters. Overrides the wave plan's distance.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NumberRange? Distance { get; init; }

    [JsonIgnore]
    public override string Key => Id;
}

public sealed record PoolCreature
{
    /// <summary>The SDB monster id.</summary>
    public required uint Monster { get; init; }

    /// <summary>How many come when the role picks this one.</summary>
    public NumberRange Count { get; init; } = new(1, 1);

    /// <summary>How often the role picks this one compared to the others.</summary>
    public uint Weight { get; init; } = 1;
}
