using System;

namespace GameServer;

public static class ShardTime
{
    public static int Diff(uint a, uint b) => unchecked((int)(a - b));

    public static int Compare(uint a, uint b) => a == b ? 0 : a == 0 ? -1 : b == 0 ? 1 : Diff(a, b) < 0 ? -1 : 1;

    public static bool Before(uint a, uint b) => Compare(a, b) < 0;

    public static bool AtOrBefore(uint a, uint b) => Compare(a, b) <= 0;

    public static bool After(uint a, uint b) => Compare(a, b) > 0;

    public static bool AtOrAfter(uint a, uint b) => Compare(a, b) >= 0;

    public static uint Max(uint a, uint b) => Compare(a, b) >= 0 ? a : b;

    public static uint Min(uint a, uint b) => Compare(a, b) <= 0 ? a : b;

    public static uint Since(uint now, uint then) => then == 0 ? int.MaxValue : (uint)Math.Max(0, Diff(now, then));
}
