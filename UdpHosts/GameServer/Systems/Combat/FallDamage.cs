using System;
using AeroMessages.GSS.Character;
using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.Systems.Aptitude;
using Serilog;
using Shared.Content.Movement;

namespace GameServer.Systems.Combat;

/// <summary>
///     Damage from hard landings. The client sends nothing about a fall, so the server takes the downward speed of the
///     last movement report in the air once one is on the ground again. Speeds and damage are the client's console
///     variables.
/// </summary>
public static class FallDamage
{
    // Holds the heavy landing sound
    private const uint LandingEffectId = 2281;

    // The damage type the live servers used
    private const byte DamageType = 3;

    private static readonly ILogger Logger = Log.ForContext(typeof(FallDamage));

    private static FallDamageTier[] _tiers;

    private static FallDamageTier[] Tiers => _tiers ??= [Tier(1, 35f, 0.2f), Tier(2, 65f, 1.2f), Tier(3, 105f, 2f)];

    public static void OnMovement(IShard shard, CharacterEntity character, MovementPoseData pose)
    {
        if (!character.IsPlayerControlled)
        {
            return;
        }

        var movestate = new MovementStateContainer { MovementStateValue = (ushort)pose.PosRotState.MovementState }.Movestate;
        var report = new FallReport(
            Airborne: character.IsAirborne,
            DownSpeed: -pose.Velocity.Z,
            JetsFiring: movestate is Movestate.Jetpack or Movestate.JetpackSprint,
            Gliding: movestate is Movestate.Glider or Movestate.GliderThrusters or Movestate.GliderStalling,
            InWater: (pose.WaterLevelAndDesc & 0x0F) > 0,
            Riding: character.IsAttached || movestate == Movestate.Occupant,
            Immune: character.HasCombatFlag(CombatFlag.ImmuneFalldamage));

        if (character.Falls.Report(report, shard.CurrentTimeLong) is not { } speed || !character.IsAlive)
        {
            return;
        }

        var amount = (int)MathF.Round(character.MaxHealth.Value * FallDamageTier.ShareAt(Tiers, speed));
        if (amount <= 0)
        {
            return;
        }

        Logger.Debug("{Character} landed at {Speed:0.0} m/s and takes {Amount} falling damage", character, speed, amount);
        shard.Abilities.DoApplyEffect(LandingEffectId, character, new Context(shard, character) { InitTime = shard.CurrentTime });
        shard.Damage.ApplyDamage(character, amount, null, new DamageInfo(amount, DamageType, false, DamageOrigin.Collision));
    }

    private static FallDamageTier Tier(int number, float speed, float share) => new(
        SDBInterface.GetConsoleVariableFloat($"tweak.FallDamageTier{number}Threshold", speed),
        SDBInterface.GetConsoleVariableFloat($"tweak.FallDamageTier{number}DamageHealth", share));
}
