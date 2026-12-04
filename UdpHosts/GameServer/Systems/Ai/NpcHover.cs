using System.Collections.Generic;

namespace GameServer.Systems.Ai;

public static class NpcHover
{
    private static readonly Dictionary<uint, float> _heights = new()
    {
        [2289] = 3.0f,
        [2410] = 1.6f,
    };

    public static float HeightFor(uint monsterTypeId) => _heights.GetValueOrDefault(monsterTypeId);
}
