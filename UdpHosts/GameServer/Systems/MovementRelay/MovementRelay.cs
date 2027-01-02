using System;
using System.Numerics;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Protocol;
using Serilog;

namespace GameServer.Systems.MovementRelay;

public class MovementRelay
{
    private const int MaxPoseLogs = 5;
    private const float _confirmedPoseTolerance = 0.001f;

    private static readonly ILogger _logger = Log.ForContext<MovementRelay>();

    private readonly Shard _shard;
    private int _poseLogCount;

    public MovementRelay(Shard shard)
    {
        _shard = shard;
    }

    public void CharacterMovementInput(INetworkClient client, IEntity entity, AeroMessages.GSS.Character.Command.MovementInput input)
    {
        var character = entity as Entities.Character.CharacterEntity;

        // Update our data based on the clients input
        var poseData = input.PoseData;
        var posRotState = poseData.PosRotState;
        var reportedPosition = posRotState.Pos;
        var beforeTeleport = character.IsBeforeTeleport(input.ShortTime);
        if ((poseData.Flags & MovementPoseFlags.PosRotState) != 0 && character.RejectsReportedPosition(reportedPosition, input.ShortTime))
        {
            posRotState.Pos = character.Position;
            poseData.PosRotState = posRotState;
            poseData.Velocity = Vector3.Zero;
        }

        if (_poseLogCount < MaxPoseLogs)
        {
            _poseLogCount++;
            _logger.Debug("MovementInput {Entity} flags={PoseFlags} hasAim={HasAim} pos={Position} rot={Rotation} aim={Aim} headingPitch={HeadingPitch} headingYaw={HeadingYaw}",
                character.EntityId,
                poseData.Flags,
                (poseData.Flags & MovementPoseFlags.Aim) != 0,
                posRotState.Pos,
                posRotState.Rot,
                poseData.Aim,
                (float)input.HeadingPitch,
                (float)input.HeadingYaw);
        }

        if (input.InterpolationDelay > 0 && character.InterpolationDelayMs != input.InterpolationDelay * 5u)
        {
            _logger.Verbose("{Character} interpolation delay {Old} -> {New} ms", character, character.InterpolationDelayMs, input.InterpolationDelay * 5u);
            character.InterpolationDelayMs = input.InterpolationDelay * 5u;
        }

        character.SetPoseData(poseData, input.ShortTime);

        if ((poseData.Flags & MovementPoseFlags.Aim) == 0)
        {
            character.Heading = new Vector2((float)input.HeadingPitch, (float)input.HeadingYaw);
            character.SetAimDirection(AimFromHeading(character.Heading.X, character.Heading.Y));
        }

        // Record a sample so the pose can be interpolated/predicted between updates
        character.RecordMovementSample(new MovementSample
        {
            ShortTime = input.ShortTime,
            Position = poseData.PosRotState.Pos,
            Orientation = poseData.PosRotState.Rot,
            Velocity = poseData.Velocity,
            Aim = character.AimDirection,
            MovementState = posRotState.MovementState,
            HorizontalInput = input.HorizontalInput,
            VerticalInput = input.VerticalInput,
            InputFlags = input.InputFlags
        });

        bool sendJumpActioned = poseData.TimeSinceLastJump < character.TimeSinceLastJump; // Compare the old value before updating
        character.TimeSinceLastJump = poseData.TimeSinceLastJump;

        character.IsAirborne = poseData.GroundTimePositiveAirTimeNegative < 0;

        var movementStateValue = posRotState.MovementState;
        character.MovementStateContainer.MovementStateValue = (ushort)movementStateValue;

        // A report from before a move by the server, or without a position, says nothing about a fall
        if (!beforeTeleport && (poseData.Flags & MovementPoseFlags.PosRotState) != 0)
        {
            Combat.FallDamage.OnMovement(_shard, character, poseData);
        }

        character.JetEnergy.Simulate(input.ShortTime, (ushort)movementStateValue, poseData.Velocity, character.EnergyParams, character.GetJetEnergyCosts());
        var jetpackEnergy = character.JetEnergy.Encode(character.EnergyParams.Max);

        // Update with physics
        _shard.Physics.UpdateEntity(character);

        var poseMatches = Vector3.DistanceSquared(character.Position, reportedPosition) <= _confirmedPoseTolerance * _confirmedPoseTolerance
            && character.Orientation == posRotState.Rot;

        // Confirm the pose with the client
        var confirmedPose = new ConfirmedPoseUpdate
        {
            PoseData = new MovementPoseData
            {
                ShortTime = input.ShortTime,
                Flags = (poseMatches ? MovementPoseFlags.None : MovementPoseFlags.PosRotState) | (beforeTeleport ? MovementPoseFlags.PosRotState | MovementPoseFlags.Aim : 0) | (poseData.Flags & MovementPoseFlags.DoubleJumpUsed),
                WaterLevelAndDesc = poseData.WaterLevelAndDesc,
                PosRotState = new MovementPosRotState
                            {
                                Pos = character.Position,
                                Rot = character.Orientation,
                                MovementState = movementStateValue
                            },
                Velocity = character.Velocity,
                Aim = character.AimDirection,
                JetpackEnergy = jetpackEnergy,
                GroundTimePositiveAirTimeNegative = poseData.GroundTimePositiveAirTimeNegative, // Somehow affects gravity
                TimeSinceLastJump = poseData.TimeSinceLastJump,
                HaveDebugData = 0
            },
            NextShortTime = _shard.CurrentShortTime
        };
        client.NetChannels[ChannelType.UnreliableGss].SendMessage(confirmedPose, character.EntityId);

        // Forward update to remote clients
        var relayShortTime = _shard.CurrentShortTime;
        var currentPose = new CurrentPoseUpdate
        {
            Data = new AeroMessages.GSS.CurrentPoseUpdateData
            {
                Flags = 0x00,
                ShortTime = relayShortTime,
                Lateness = GetInputLateness(relayShortTime, input.ShortTime),
                MovementState = (ushort)character.MovementState,
                Position = character.Position,
                Rotation = character.Orientation,
                Aim = character.AimDirection,
            }
        };

        if (sendJumpActioned)
        {
            character.RecordJump(_shard.CurrentTime);
            _shard.EntityMan.SendToScoped(character, new JumpActioned { ShortTime = input.ShortTime });
        }

        _shard.EntityMan.SendToScoped(character, currentPose);
    }

    public void VehicleMovementInput(INetworkClient client, IEntity entity, AeroMessages.GSS.Vehicle.Command.MovementInput input)
    {
        var vehicle = entity as Entities.Vehicle.VehicleEntity;
        var now = _shard.CurrentTime;
        var elapsed = ShardTime.Since(now, vehicle.LastInputTime) / 1000f;
        if (vehicle.LastInputTime != 0 && elapsed > 0.005f && elapsed < 0.5f)
        {
            vehicle.Velocity = (input.Position - vehicle.Position) / elapsed;
        }

        vehicle.LastInputTime = now;
        vehicle.SetPoseData(input);

        _shard.Physics.StopVehicleCoast(vehicle);
        _shard.Physics.UpdateEntity(vehicle);

        if (vehicle.ControllingPlayer?.CharacterEntity != null)
        {
            var character = vehicle.ControllingPlayer.CharacterEntity;
            character.SetPosition(input.Position);
            CharacterMovementInput(client, character, new AeroMessages.GSS.Character.Command.MovementInput()
            {
                ShortTime = client.AssignedShard.CurrentShortTime,
                PoseData = new MovementPoseData()
                {
                    ShortTime = client.AssignedShard.CurrentShortTime,
                    Flags = MovementPoseFlags.PosRotState,
                    WaterLevelAndDesc = 0,
                    PosRotState = new MovementPosRotState()
                    {
                        Pos = input.Position,
                        Rot = character.Orientation,
                        MovementState = unchecked((short)0xd000)
                    },
                    Velocity = character.Velocity,
                    JetpackEnergy = 0x639c,
                    GroundTimePositiveAirTimeNegative = 0,
                    TimeSinceLastJump = character.TimeSinceLastJump,
                    HaveDebugData = 0
                }
            });
        }
    }

    /// <summary>
    ///     Resolves a shard entity id to its <see cref="CharacterEntity" /> (the relay owns the shard's entity map;
    ///     lower layers such as the physics engine must not look entities up through the shard themselves).
    /// </summary>
    /// <param name="entityId">The shard entity id to resolve.</param>
    /// <param name="character">Receives the character when the id maps to one; otherwise null.</param>
    /// <returns>True when the id resolves to a <see cref="CharacterEntity" />; false otherwise.</returns>
    public bool TryGetCharacter(ulong entityId, out CharacterEntity character)
    {
        character = null;
        return _shard.Entities.TryGetValue(entityId, out var entity)
            && (character = entity as CharacterEntity) != null;
    }

    /// <summary>
    ///     The shard's current short time (the movement sample/pose clock).
    /// </summary>
    /// <returns>The shard's current short time.</returns>
    public ushort GetShortTime() => _shard.CurrentShortTime;

    /// <summary>
    ///     Relays a pose the physics engine synced back onto a dynamically-simulated character: records a movement
    ///     sample (so the pose can be interpolated/predicted between updates) and forwards a <see cref="CurrentPoseUpdate" />
    ///     to the players scoped to the character. This is the physics counterpart of <see cref="CharacterMovementInput" />,
    ///     which relays client-authoritative poses for kinematic players.
    /// </summary>
    /// <param name="character">The dynamically-simulated character whose pose was synced back.</param>
    /// <param name="shortTime">The short time the pose is stamped with.</param>
    public void RelayDynamicCharacterPose(CharacterEntity character, ushort shortTime)
    {
        // Record a sample so the pose can be interpolated/predicted between updates
        character.RecordMovementSample(new MovementSample
        {
            ShortTime = shortTime,
            Position = character.Position,
            Orientation = character.Orientation,
            Velocity = character.Velocity,
            MovementState = character.MovementState,
        });

        // Forward update to remote clients
        var currentPose = new CurrentPoseUpdate
        {
            Data = new AeroMessages.GSS.CurrentPoseUpdateData
            {
                Flags = 0x00,
                ShortTime = character.MovementShortTime,
                Lateness = 0,
                MovementState = (ushort)character.MovementState,
                Position = character.Position,
                Rotation = character.Orientation,
                Aim = character.AimDirection,
            }
        };
        _shard.EntityMan.SendToScoped(character, currentPose);
    }

    private static byte GetInputLateness(ushort relayShortTime, ushort inputShortTime)
    {
        var lateness = MovementSample.MsSince(inputShortTime, relayShortTime);
        return lateness >= 0x8000 ? (byte)0 : (byte)Math.Min(lateness, byte.MaxValue);
    }

    /// <summary>
    ///     Rebuilds a world-space aim direction from the movement command's heading half-floats. The client
    ///     carries heading as yaw = atan2(dir.X, dir.Y) and pitch = asin(dir.Z), which inverts to
    ///     (cos(pitch) * sin(yaw), cos(pitch) * cos(yaw), sin(pitch)).
    /// </summary>
    /// <param name="headingPitch">The pitch component of the heading.</param>
    /// <param name="headingYaw">The yaw component of the heading.</param>
    /// <returns>A normalized aim direction, or zero when the heading is degenerate.</returns>
    private static Vector3 AimFromHeading(float headingPitch, float headingYaw)
    {
        float cosPitch = MathF.Cos(headingPitch);
        var aim = new Vector3(cosPitch * MathF.Sin(headingYaw), cosPitch * MathF.Cos(headingYaw), MathF.Sin(headingPitch));
        return aim.LengthSquared() > 1e-6f ? Vector3.Normalize(aim) : Vector3.Zero;
    }
}