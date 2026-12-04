namespace GameServer.Systems.Aptitude.Cooldowns;

public sealed class CooldownEntry
{
    public uint Start { get; set; }
    public uint Ready { get; set; }
    public byte Flags { get; set; }
    public uint Duration { get; set; }
    public uint Window { get; set; }

    public bool PreventReset => (Flags & CooldownFlags.PreventReset) != 0;

    public bool IsRunning(uint now) => unchecked((int)(now - Ready)) < 0;

    public bool IsSpent(uint now) => unchecked((int)(now - Ready - Window)) >= 0;
}
