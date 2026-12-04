using System;
using System.Numerics;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Movement;

public class RopePullCommand : Command, ICommand
{
    private const float _stopDistance = 2f;
    private const float _defaultSpeed = 20f;
    private const float _lift = 2f;

    private RopePullCommandDef Params;

    public RopePullCommand(RopePullCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        result.SetPass();
        if (context.Self is not CharacterEntity pulled || !pulled.IsAlive || pulled.HasCombatFlag(CombatFlag.ImmunePhysics) || context.Targets.Count == 0)
        {
            return;
        }

        var anchor = context.Targets.Peek();
        var offset = anchor.Position - pulled.Position;
        var horizontal = new Vector3(offset.X, offset.Y, 0f);
        var distance = horizontal.Length();
        if (distance <= _stopDistance)
        {
            return;
        }

        var travel = distance - _stopDistance;
        if (Params.Range > 0f)
        {
            travel = MathF.Min(travel, Params.Range);
        }

        var speed = Params.Speed > 0f ? Params.Speed : _defaultSpeed;
        var seconds = travel / speed;
        var velocity = (horizontal / distance * speed) + (Vector3.UnitZ * _lift);

        if (pulled.IsPlayerControlled && pulled.Player != null)
        {
            pulled.Player.NetChannels[ChannelType.ReliableGss].SendMessage(
                new ForcedMovement
                {
                    Data = new ForcedMovementData
                    {
                        Type = 5,
                        CommandId = Params.Id,
                        Params5 = new ForcedMovementType5Params
                        {
                            Velocity = velocity,
                            Time1 = context.CurrentTime,
                            Time2 = context.CurrentTime + (uint)(seconds * 1000f),
                            Unk2 = 0,
                        },
                    },
                    ShortTime = context.Shard.CurrentShortTime,
                },
                pulled.EntityId);
        }
        else if (!context.Shard.Physics.ApplyPushVelocity(pulled, velocity, seconds))
        {
            Logger.Debug("{Command} {CommandId} cannot pull {Entity}: no dynamic body and not player controlled", nameof(RopePullCommand), Params.Id, pulled.EntityId);
            return;
        }

        Logger.Debug("{Command} {CommandId} pulls {Entity} {Travel:0.0}m towards {Anchor} at {Speed} m/s", nameof(RopePullCommand), Params.Id, pulled.EntityId, travel, anchor, speed);
    }
}
