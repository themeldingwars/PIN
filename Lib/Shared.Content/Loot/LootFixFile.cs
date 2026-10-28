using System.Collections.Generic;

namespace Shared.Content.Loot;

/// <summary>A file in <c>loot-fixes/</c>, named after the family of its fixes, e.g. <c>brontodons</c>.</summary>
public sealed record LootFixFile(string Family, IReadOnlyList<LootFix> Fixes);
