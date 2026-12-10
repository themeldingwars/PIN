using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shared.Content.Loot;

/// <summary>
///     Items an SDB loot table drops on top of its own, for drops the 1962 SDB is missing. Lives in
///     <c>loot-fixes/&lt;family&gt;.json</c>.
/// </summary>
public sealed record LootFix : ContentEntry
{
    public required string Id { get; init; }

    /// <summary>The SDB loot table, <c>dbitems::LootTable</c>.</summary>
    public required uint Table { get; init; }

    public required IReadOnlyList<LootFixItem> Items { get; init; }

    [JsonIgnore]
    public override string Key => Id;
}
