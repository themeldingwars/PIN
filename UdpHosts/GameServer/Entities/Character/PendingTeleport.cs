using System.Numerics;

namespace GameServer.Entities.Character;

public readonly record struct PendingTeleport(Vector3 Destination, uint EffectiveTime, bool HoldMovement);
