using System.Text.Json.Serialization;
using GameServer.StaticDB;

namespace GameServer.Systems.Aptitude.Cooldowns;

[JsonConverter(typeof(SnakeCaseEnumConverter<CooldownScope>))]
public enum CooldownScope
{
    All,
    MainSlots,
    Category,
    Ability,
}
