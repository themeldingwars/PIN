using System.Collections.Generic;

namespace Shared.Content;

/// <summary>A file of a kind that isn't per zone, named after the family of its entries, e.g. <c>centauri</c>.</summary>
public sealed record ContentFile<T>(string Family, IReadOnlyList<T> Entries)
    where T : ContentEntry;
