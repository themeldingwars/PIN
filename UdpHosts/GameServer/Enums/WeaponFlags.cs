using System.Collections.Generic;

namespace GameServer.Enums;

public readonly record struct WeaponFlags(uint Raw)
{
    // Treated as a value in MaybeApplyWeaponTweak
    public enum ChargeupMode : byte
    {
        None = 0,
        FullCharge = 1,
        ScaledCharge = 2,
        DecayingCharge = 3,
        AutoCharge = 4,
        Heat = 5,
        ClipCharge = 6,
        FullChargeAlt = 7
    }

    public enum BurstTargetSource : byte
    {
        None = 0,
        AimOnFire = 1,
        AimWhileHeld = 2,
        BurstAbility = 3
    }

    /// <summary>
    /// Alters chargeup gauge behavior
    /// </summary>
    public ChargeupMode Chargeup =>
        (ChargeupMode)((Raw & 7u) >> 0);

    /// <summary>
    /// Alters WeaponTarget behavior
    /// </summary>
    public BurstTargetSource TargetSource =>
        (BurstTargetSource)((Raw >> 7) & 3u);

    /// <summary>
    /// 81% of all weapon templates have this flag. Primary and alt fire modes share ammo and various state
    /// </summary>
    public bool LinkedModes => (Raw & (1u << 3)) != 0;

    /// <summary>
    /// When set each burst requires pressing the fire button
    /// </summary>
    public bool BoltAction => (Raw & (1u << 4)) != 0;

    /// <summary>
    /// Set on some primaries, couple of cases where its set on the alt-fire but not the main-fire "alt-fire availability". "Alternate fire can be selected while primary is firing / not in chargeup state"
    /// </summary>
    public bool AltFireAvailable => (Raw & (1u << 5)) != 0;

    /// <summary>
    /// ???
    /// </summary>
    public bool Unk6 => (Raw & (1u << 6)) != 0;

    public bool Beam => (Raw & (1u << 9)) != 0;

    /// <summary>
    /// "trigers a beam reticle efect during main fire handler"
    /// </summary>
    public bool LaserMG => (Raw & (1u << 10)) != 0;

    /// <summary>
    /// The weapon does not start a reload
    /// </summary>
    public bool NoReload => (Raw & (1u << 11)) != 0;

    /// <summary>
    /// "gates the chargeup spin-wait at fire time"
    /// </summary>
    public bool MaybeChargeupHold => (Raw & (1u << 12)) != 0;

    /// <summary>
    /// Rounds and ammo per burst scale with the chargeup, from the min per burst values up to the full ones (FUN_007bda90)
    /// </summary>
    public bool ChargeScaledAmmo => (Raw & (1u << 13)) != 0;

    /// <summary>
    /// Changes something in FireWeapon "special alt mode"
    /// </summary>
    public bool HealBeam => (Raw & (1u << 14)) != 0;

    /// <summary>
    /// Fusion Cannon and Railgun/Tesla
    /// </summary>
    public bool SpecialStop => (Raw & (1u << 15)) != 0;

    /// <summary>
    /// ???
    /// </summary>
    public bool Unk16 => (Raw & (1u << 16)) != 0;

    public static implicit operator WeaponFlags(uint raw) => new(raw);

    public override string ToString()
    {
        var parts = new List<string>();
        parts.Add(Chargeup.ToString());

        CheckAndAdd(parts, "LinkedModes", LinkedModes);
        CheckAndAdd(parts, "BoltAction", BoltAction);
        CheckAndAdd(parts, "AltFireAvailable", AltFireAvailable);
        CheckAndAdd(parts, "Unk6", Unk6);
        CheckAndAdd(parts, TargetSource.ToString(), TargetSource != BurstTargetSource.None);
        CheckAndAdd(parts, "Beam", Beam);
        CheckAndAdd(parts, "LaserMG", LaserMG);
        CheckAndAdd(parts, "NoReload", NoReload);
        CheckAndAdd(parts, "MaybeChargeupHold", MaybeChargeupHold);
        CheckAndAdd(parts, "ChargeScaledAmmo", ChargeScaledAmmo);
        CheckAndAdd(parts, "HealBeam", HealBeam);
        CheckAndAdd(parts, "SpecialStop", SpecialStop);
        CheckAndAdd(parts, "Unk16", Unk16);

        return $"0x{Raw:X5} [{string.Join(", ", parts)}]";
    }

    private static void CheckAndAdd(List<string> parts, string name, bool value)
    {
        if (value)
        {
            parts.Add(name);
        }
    }
}