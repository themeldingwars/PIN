using System.Text.Json.Serialization;
using GameServer.StaticDB;

namespace GameServer.Systems.Aptitude;

[JsonConverter(typeof(SnakeCaseEnumConverter<AbilityTriggerEvent>))]
public enum AbilityTriggerEvent
{
    Spawn,
    CStateChanged,
    HealthChanged,
    HealthAtZero,
    DamageDealt,
    DamageTaken,
    HealingDealt,
    HealingReceived,
    AbilityActivated,
    Kill,
    WeaponChanged,
    Respawned,
    DeployableSpawned,
    SinAcquired,
}
