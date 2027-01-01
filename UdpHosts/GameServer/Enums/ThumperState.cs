namespace GameServer.Enums;

public enum ThumperState : byte
{
    NONE = 0,
    AWAITING_CLEARANCE = 1,
    LANDING = 2,
    WARMINGUP = 3,
    THUMPING = 4,
    CLOSING = 5,
    COMPLETED = 6,
    LEAVING = 7,
    DESTROYED = 8,
    RESERVED = 9
}

public static class ThumperStateExtension
{
    // The countdowns of the 1.6 and 1.7 replays, the same in all 13 thumps recorded from the calldown on. LANDING isn't
    // the SDB's calldown_time_ms (12 s), LEAVING isn't 12 s. DESTROYED is a guess, none of them got destroyed.
    // AWAITING_CLEARANCE lasted a fraction of a second (0.1 to 0.5 s), 0.4 s is a guess within it.
    public static uint CountdownTime(this ThumperState state)
    {
        return state switch
               {
                   ThumperState.AWAITING_CLEARANCE => 400,
                   ThumperState.LANDING => 16_650,
                   ThumperState.WARMINGUP => 10_000,
                   ThumperState.THUMPING => 300_000,
                   ThumperState.CLOSING => 6_000,
                   ThumperState.COMPLETED => 120_000,
                   ThumperState.LEAVING => 13_000,
                   ThumperState.DESTROYED => 10_000,
                   ThumperState.RESERVED => 30_000,
                   _ => 0,
               };
    }
}
