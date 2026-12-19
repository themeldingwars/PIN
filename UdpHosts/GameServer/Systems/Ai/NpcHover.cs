using System.Collections.Generic;
using System.Globalization;
using GameServer.Systems.Ai.Behavior;

namespace GameServer.Systems.Ai;

public static class NpcHover
{
    private const float _minOffset = 0.5f;

    private static readonly string[] _offsetParams = ["groundOffsetGoal", "groundOffset"];

    private static readonly Dictionary<uint, float> _heights = new()
    {
        [586] = 2.5f,
        [1249] = 1.7f,
        [1442] = 2.7f,
        [1597] = 2.5f,
        [1776] = 2.3f,
        [1777] = 2.3f,
        [1778] = 2.3f,
        [1779] = 2.3f,
        [1780] = 2.3f,
        [2156] = 1.5f,
        [2171] = 2.0f,
        [2289] = 3.0f,
        [2410] = 3.2f,
        [2412] = 2.4f,
        [2449] = 2.5f,
        [2450] = 2.5f,
        [3046] = 1.5f,
        [3247] = 2.5f,
    };

    public static float HeightFor(uint monsterTypeId, string behavior)
    {
        var parsed = BehaviorParser.Parse(behavior);
        foreach (var key in _offsetParams)
        {
            if (parsed.TryGetParam(key, out var text) && float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var offset) && offset >= _minOffset)
            {
                return offset;
            }
        }

        return _heights.GetValueOrDefault(monsterTypeId);
    }
}
