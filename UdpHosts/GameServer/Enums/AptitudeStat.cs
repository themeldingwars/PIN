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
    XpBoost = 28,
    ResourceBoost = 29,
    MoneyBoost = 30,
    AirResistance = 31,
    XpPermanent = 32,
    WeaponChargeupMod = 33,
    XpZone = 34,
    ResourcePermanent = 35,
    ResourceZone = 36,
    Unknown_37 = 37,
    HealthRegen = 38,
    WeaponDamageDealtMod = 39,
    HealingDealt = 40, // appears in effect 12728 together with ApplySinCard
    MoneyPermanent = 41,
    MoneyZone = 42,
    XpVip = 43,
    ResourceVip = 44,
    MoneyVip = 45,
    XpEvent = 47,
    ResourceEvent = 48,
    MoneyEvent = 49,
    TurnSpeed = 50,
    ReputationBoost = 51,
    ReputationPermanent = 52,
    ReputationZone = 53,
    ReputationVip = 54,
    ReputationEvent = 55,
    HkmChargeRate = 56, // HKM Enhancer item "+25% HKM Ability Charge Up Speed" (effect 12757); Supercharge 15293 x0 while active; server-only
    Unknown_57 = 57,

    // FIXME: These are on the combat controller and we use fake ids until we've mapped them to the correct indexes above so that we can reference them by name instead.
    TimeDilation = 9910,
}