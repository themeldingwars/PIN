using System;
using System.Collections.Generic;
using System.Numerics;
using AeroMessages.GSS;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities.Character;
using GameServer.Enums;
using GameServer.Protocol;
using GameServer.StaticDB.Records.aptfs;

namespace GameServer.Systems.Aptitude.Commands.Impact;

public class ApplyImpulseCommand : Command, ICommand
{
    private const float _npcImpulseSeconds = 0.5f;

    private ApplyImpulseCommandDef Params;

    public ApplyImpulseCommand(ApplyImpulseCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        result.SetPass();
        float speed = AbilitySystem.RegistryOp(context.Register, Params.Speed, (Operand)Params.SpeedRegop);
        if (speed == 0f)
        {
            return;
        }

        var targets = new List<IAptitudeTarget>(context.Targets);
        if (targets.Count == 0)
        {
            targets.Add(context.Self);
        }

        foreach (var target in targets)
        {
            if (target is not CharacterEntity character || !character.IsAlive || character.HasCombatFlag(CombatFlag.ImmunePhysics))
            {
                continue;
            }

            var velocity = Direction(character) * speed;
            if (character.IsPlayerControlled && character.Player != null)
            {
                character.Player.NetChannels[ChannelType.ReliableGss].SendMessage(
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
                                Time2 = context.CurrentTime + Math.Max(1u, Params.Duration),
                                Unk2 = 0,
                            },
                        },
                        ShortTime = context.Shard.CurrentShortTime,
                    },
                    character.EntityId);
            }
            else
            {
                context.Shard.Physics.ApplyPushVelocity(character, velocity, Params.Duration > 0 ? Params.Duration / 1000f : _npcImpulseSeconds);
            }

            Logger.Debug("{Command} {CommandId} impulse {Velocity} on {Entity}", nameof(ApplyImpulseCommand), Params.Id, velocity, character.EntityId);
        }
    }

    private Vector3 Direction(CharacterEntity character)
    {
        var aim = character.AimDirection.LengthSquared() > 0.0001f ? Vector3.Normalize(character.AimDirection) : Vector3.UnitY;
        var horizontal = new Vector3(aim.X, aim.Y, 0f);
        if (Params.Alongvelocity == 1)
        {
            var moving = new Vector3(character.Velocity.X, character.Velocity.Y, 0f);
            if (moving.LengthSquared() > 0.01f)
            {
                horizontal = moving;
            }
        }

        horizontal = horizontal.LengthSquared() > 0.0001f ? Vector3.Normalize(horizontal) : Vector3.UnitY;
        if (Params.Yawangle != 0f)
        {
            horizontal = Vector3.Transform(horizontal, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Params.Yawangle * MathF.PI / 180f));
        }

        if (Params.Loftangle == 0f && Params.Alongvelocity == 0)
        {
            return Params.Yawangle == 0f ? aim : horizontal;
        }

        var loft = Params.Loftangle * MathF.PI / 180f;
        return Vector3.Normalize((horizontal * MathF.Cos(loft)) + (Vector3.UnitZ * MathF.Sin(loft)));
    }
}
