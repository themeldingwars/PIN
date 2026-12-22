using GameServer.Systems.Aptitude;

namespace GameServer.Entities.Character;

public sealed class AppendagePool
{
    public uint CommandId { get; init; }
    public uint PoolId { get; init; }
    public string Hardpoint { get; init; } = string.Empty;
    public byte DamageResponse { get; init; }
    public int MaxHealth { get; init; }
    public int Health { get; set; }
    public uint? DepletedEffect { get; init; }
    public uint HitMaterial { get; init; }
    public EffectState Source { get; init; }
    public bool IsArmor => MaxHealth > 0 && Hardpoint.Length > 0;

    // A pool with health but no hardpoint covers the whole body, like the Ultra Culex's bubble
    public bool IsShield => MaxHealth > 0 && Hardpoint.Length == 0;
}
