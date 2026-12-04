using System.Text.Json.Serialization;
using GameServer.StaticDB;

namespace GameServer.Systems.Combat;

/// <summary>
///     What applied a damage instance.
/// </summary>
[JsonConverter(typeof(SnakeCaseEnumConverter<DamageOrigin>))]
public enum DamageOrigin
{
    Weapon,
    Ability,
    Collision,
}
