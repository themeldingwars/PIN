namespace Shared.Content.Loot;

public sealed record LootFixItem
{
    /// <summary>The SDB item, <c>dbitems::RootItem</c>.</summary>
    public required uint Item { get; init; }

    /// <summary>A weight or a percentage, depending on the table's roll mode, like the SDB's own probability.</summary>
    public int Probability { get; init; } = 1;

    public NumberRange Count { get; init; } = new(1, 1);
}
