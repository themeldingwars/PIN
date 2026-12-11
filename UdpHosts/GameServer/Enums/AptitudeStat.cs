namespace GameServer.Enums;

public enum AptitudeStat : ushort
{
    // TODO: Map out these
    Speed = 1,
    ForwardSpeed = 2, // 1189
    JumpHeight = 3, // 1189
    DamageTaken = 4, // Damage Resistance? Boomerang, Heavy Armor, invincibility (ability 31333)
    DamageDealt = 5, // 1189
    Health = 6, // 1189
    MaxHealth = 7, // 1189
    Shields = 8, // 1189
    MaxShields = 9, // 1189
    AirControl = 10, // Air Control? Based on Hover Mode, command 859100 is loading Hover Mode Air Control stat right before 859099 which modifies this stat
    Energy = 11,
    MaxEnergy = 12,
    EnergyRechargeDelay = 13,
    EnergyRechargeRate = 14,
    ThrustStrength = 15,
    ThrustAirControl = 16, // Air Control? Based Engineer Overclock
    Friction = 17,
    SinBonus = 18,
    SinVulnerability = 19,
    MaxTurnRate = 20, // Seems confirmed by msg 551119, command 1120999, effect 11686
    FireRateModifier = 21,
    AmmoConsumption = 22, // Based on Overcharge command 1626508, seems to hold up
    AccuracyModifier = 23,
    CooldownModifier = 24,
    Progress = 25, // Unused in 1962?

    // ability 30945 (Repair Station - death),
    // 40536. PvP Healing Ball - Burst ;
    // Melding Ultra Culex Weapon Burst Ability ;
    // 39980. Place Mine On Back destroy self ;
    // 39329. Melding Bomber Ammo Impact Effect ;
    // 39226. Chosen Warzone Event (SoW) - EMP Pickup ; Ability called from powerup proximity
    // 34815. Healing Ball - Airburst ;
    // 34604. Null Healing Grenade Impact Ability ; Nullifies healing done to anyone it hits
    HealingReceived = 26,

    Gravity = 27,
    ExperienceMult = 28,
    Unknown_29 = 29,
    Unknown_30 = 30,
    AirResistance = 31,
    Unknown_32 = 32,
    WeaponChargeupMod = 33,
    Unknown_34 = 34,
    Unknown_35 = 35,
    Unknown_36 = 36,
    Unknown_37 = 37,
    HealthRegen = 38,
    WeaponDamageDealtMod = 39,
    HealingDealt = 40, // appears in effect 12728 together with ApplySinCard
    Unknown_41 = 41,
    Unknown_42 = 42,
    Unknown_43 = 43, // VIP Related
    Unknown_44 = 44, // No modifiers in 1962?
    Unknown_45 = 45, // VIP Related
    FriendshipBoost = 47,
    Unknown_48 = 48, // No modifiers 1962?
    Unknown_49 = 49, // No modifiers 1962?
    TurnSpeed = 50,
    Unknown_54 = 54, // VIP Related
    Unknown_55 = 55, // No modifiers 1962?
    HkmChargeRate = 56, // HKM Enhancer item "+25% HKM Ability Charge Up Speed" (effect 12757); Supercharge 15293 x0 while active; server-only
    Unknown_57 = 57,

    // FIXME: These are on the combat controller and we use fake ids until we've mapped them to the correct indexes above so that we can reference them by name instead.
    TimeDilation = 9910,
}