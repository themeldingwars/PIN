using System;
using System.Numerics;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Event;
using GameServer.Protocol;

namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    private const int MaxConfirmedPushOffsetMs = 1000;
    private const int PushLeadMarginMs = 30;
    private const int MinPushLeadMs = 50;
    private const int MaxPushLeadMs = 300;

    public uint ConfirmedMovementTime => unchecked(Shard.CurrentTime + (uint)(short)(MovementShortTime - (ushort)Shard.CurrentTime));

    public uint SendVelocityImpulse(uint commandId, Vector3 velocity, uint time, uint durationMs)
    {
        var now = Shard.CurrentTime;
        var confirmed = ConfirmedMovementTime;
        var inputAge = unchecked((int)(now - confirmed));
        if (Math.Abs(inputAge) >= MaxConfirmedPushOffsetMs)
        {
            confirmed = now;
            inputAge = 0;
        }

        var lead = Math.Clamp(inputAge + PushLeadMarginMs, MinPushLeadMs, MaxPushLeadMs);
        var from = unchecked((int)(time - now)) > 0 ? time : now;
        var start = unchecked(from + (uint)lead);
        Player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new ForcedMovement
            {
                Data = new ForcedMovementData
                {
                    Type = 5,
                    CommandId = commandId,
                    Params5 = new ForcedMovementType5Params
                    {
                        Velocity = velocity,
                        Time1 = start,
                        Time2 = unchecked(start + Math.Max(1u, durationMs)),
                        Unk2 = 0,
                    },
                },
                ShortTime = unchecked((ushort)confirmed),
            },
            EntityId);
        return start;
    }
}
