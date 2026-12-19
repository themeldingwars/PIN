namespace GameServer;

/// <summary>
///     What an instance was made for. Its encounters read this when they spawn.
/// </summary>
/// <param name="HardMode">The hard difficulty was picked in the match queue</param>
public sealed record InstanceOptions(bool HardMode = false);
