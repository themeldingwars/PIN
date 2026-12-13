using Aero.Protocol;
using AeroMessages.GSS.Turret.Command;
using AeroMessages.GSS.Turret.View;
using GameServer.Entities.Turret;
using GameServer.Extensions;
using GameServer.Protocol;

namespace GameServer.Handlers.Gss.Turret;

/// <summary>
///     Handlers for the turret base controller view.
/// </summary>
[Typecode(GssTurretView.BaseController)]
public static class Turret_BaseController
{
    [MessageID(GssTurretCommand.PoseUpdate)]
    public static void PoseUpdate(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var poseUpdate = packet.Unpack<PoseUpdate>();
        if (shard.Entities.TryGetValue(entityId & 0xffffffffffffff00, out var entity) && entity is TurretEntity turret && turret.ControllingPlayer == player)
        {
            turret.Turret_ObserverView.CurrentPoseProp = new CurrentPoseStruct()
                 {
                    Rotation = poseUpdate.Rotation,
                    ShortTime = shard.CurrentShortTime
                 };
        }
    }

    [MessageID(GssTurretCommand.FireBurst)]
    public static void FireBurst(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var fireBurst = packet.Unpack<FireBurst>();
        if (shard.Entities.TryGetValue(entityId & 0xffffffffffffff00, out var entity) && entity is TurretEntity turret)
        {
            turret.SetFireBurst(fireBurst.Time);
        }
    }

    [MessageID(GssTurretCommand.FireEnd)]
    public static void FireEnd(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var fireEnd = packet.Unpack<FireEnd>();
        if (shard.Entities.TryGetValue(entityId & 0xffffffffffffff00, out var entity) && entity is TurretEntity turret)
        {
            turret.SetFireEnd(fireEnd.Time);
        }
    }

    [MessageID(GssTurretCommand.ReportProjectileHit)]
    public static void ReportProjectileHit(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var report = packet.Unpack<ReportProjectileHit>();
        if (player.CharacterEntity is { } gunner)
        {
            shard.ProjectileSim.OnReportedHit(gunner.EntityId, report.TraceRef, report.ShortTime, report.PhysicsMaterialId, report.StepCount * 50f * report.SegmentFraction);
        }
    }

    [MessageID(GssTurretCommand.FireWeaponProjectile)]
    public static void FireWeaponProjectile(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var fire = packet.Unpack<FireWeaponProjectile>();
        if (!shard.Entities.TryGetValue(entityId & 0xffffffffffffff00, out var entity)
            || entity is not TurretEntity turret
            || turret.ControllingPlayer != player
            || player.CharacterEntity is not { } gunner)
        {
            return;
        }

        shard.TurretSim.FirePlayerShot(turret, gunner, fire.Time, fire.Aim);
    }
}
