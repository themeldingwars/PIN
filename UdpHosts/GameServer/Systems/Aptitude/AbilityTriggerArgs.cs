using GameServer.Systems.Combat;

namespace GameServer.Systems.Aptitude;

public readonly record struct AbilityTriggerArgs(
    IAptitudeTarget Other = null,
    float Amount = 0,
    byte DamageType = 0,
    DamageOrigin? Origin = null,
    bool Critical = false,
    bool Headshot = false,
    bool Ultimate = false,
    uint AbilityId = 0);
