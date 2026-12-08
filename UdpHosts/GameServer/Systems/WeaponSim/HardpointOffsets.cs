using System.Collections.Generic;
using System.Numerics;
using GameServer.Entities.Character;

namespace GameServer.Systems.WeaponSim;

public static class HardpointOffsets
{
    private static readonly Dictionary<(uint Chassis, ushort Hardpoint), Vector3> _offsets = new()
    {
        [(30436, 6)] = new Vector3(0f, 0f, 45.91f),
    };

    public static bool TryGet(CharacterEntity character, ushort hardpoint, out Vector3 offset)
    {
        offset = default;
        return hardpoint != 0 && character.CurrentLoadout is { } loadout && _offsets.TryGetValue((loadout.ChassisID, hardpoint), out offset);
    }
}
