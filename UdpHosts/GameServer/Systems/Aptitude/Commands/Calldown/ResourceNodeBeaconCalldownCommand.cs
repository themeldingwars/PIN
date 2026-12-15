using System;
using System.Linq;
using System.Numerics;
using GameServer.Entities.Character;
using GameServer.Entities.Thumper;
using GameServer.Enums;
using GameServer.StaticDB.Records.aptfs;
using Serilog;

namespace GameServer.Systems.Aptitude.Commands.Calldown;

public class ResourceNodeBeaconCalldownCommand : Command, ICommand
{
    // Thumpers need to be 150 m apart, a reserved spot counts too except for its owner
    private const float MinSpacing = 150f;

    // The client measures the range from where it thinks the player is, the margin for the movement since is a guess
    private const float RangeTolerance = 5f;

    // The client's cvars resource.ThumperCalldownFlatRadius and FlatHeight: the ground may rise or fall 4 m within 12 m
    private const float FlatRadius = 12f;
    private const float FlatHeight = 4f;

    // The client checks the spot itself first, how it samples the ground isn't traced, so the server only stops one
    // that's well off (a guess, as in Arcfield)
    private const float GroundSlack = 1.5f;

    private static readonly ILogger _logger = Log.ForContext<ResourceNodeBeaconCalldownCommand>();

    private ResourceNodeBeaconCalldownCommandDef Params;

    public ResourceNodeBeaconCalldownCommand(ResourceNodeBeaconCalldownCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        var caller = context.Self as CharacterEntity;
        var request = context.Abilities.TryConsumeResourceNodeBeaconCalldownRequest(context.Self.EntityId);
        if (request == null || caller == null)
        {
            result.SetFail();
            return;
        }

        var position = request.Position;

        // NaN fails every comparison below the wrong way
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)
            || !(Horizontal(caller.Position, position) <= Params.MaxRange + RangeTolerance))
        {
            _logger.Information("{Caller} called a thumper down {Distance:0} m away, the beacon reaches {MaxRange} m", caller, Horizontal(caller.Position, position), Params.MaxRange);
            result.SetFail();
            return;
        }

        var blocking = context.Shard.Entities.Values
                              .OfType<ThumperEntity>()
                              .FirstOrDefault(thumper => Horizontal(thumper.Position, position) < MinSpacing
                                                         && thumper.StateInfo.State != (byte)ThumperState.DESTROYED
                                                         && !(thumper.StateInfo.State == (byte)ThumperState.RESERVED && thumper.Owner == caller));
        if (blocking != null)
        {
            _logger.Information("{Caller} called a thumper down {Distance:0} m from {Thumper}", caller, Horizontal(blocking.Position, position), blocking);
            result.SetFail();
            return;
        }

        var physics = context.Shard.Physics;
        if (physics.SampleGroundHeight(position, FlatHeight * 2, FlatHeight * 4) is { } ground && MathF.Abs(ground - position.Z) < FlatHeight)
        {
            position.Z = ground;
        }

        if (GroundProblem(physics, position, Params.Radius > 0 ? Params.Radius : 2f, Params.MaxSlope > 0 ? Params.MaxSlope : 30f) is { } problem)
        {
            _logger.Information("{Caller} called a thumper down on ground that is {Problem}", caller, problem);
            result.SetFail();
            return;
        }

        var nodeType = context.Shard.ResourceAreas.Deposit(position, context.Shard.CurrentTimeLong).NodeType;
        context.Shard.EncounterMan.CreateThumper(nodeType, position, caller, Params);
        result.SetPass();
    }

    // The slope over the calldown row's radius against its max_slope, and how far the ground rises or falls within the
    // flat radius. Null when it's fine or there's no ground to sample.
    private static string GroundProblem(Physics.PhysicsEngine physics, Vector3 position, float radius, float maxSlope)
    {
        float? Ground(float distance, float angle) =>
            physics.SampleGroundHeight(position + new Vector3(MathF.Cos(angle) * distance, MathF.Sin(angle) * distance, 0), FlatHeight * 2, FlatHeight * 4);

        var steepest = 0f;
        for (var i = 0; i < 4; i++)
        {
            if (Ground(radius, i * MathF.PI / 2) is { } a && Ground(radius, (i * MathF.PI / 2) + MathF.PI) is { } b)
            {
                steepest = MathF.Max(steepest, MathF.Atan(MathF.Abs(a - b) / (2 * radius)) * 180 / MathF.PI);
            }
        }

        if (steepest > maxSlope * GroundSlack)
        {
            return $"too steep ({steepest:0} degrees)";
        }

        var rise = 0f;
        for (var i = 0; i < 8; i++)
        {
            if (Ground(FlatRadius, i * MathF.Tau / 8) is { } height)
            {
                rise = MathF.Max(rise, MathF.Abs(height - position.Z));
            }
        }

        return rise > FlatHeight * GroundSlack ? $"not flat ({rise:0.0} m within {FlatRadius} m)" : null;
    }

    private static float Horizontal(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));
}
