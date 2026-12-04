using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude;

public sealed class AbilityTriggerRegistration
{
    public AbilityTriggerRegistration(ulong entityId, RegisterAbilityTriggerCommandDef def, Context context)
    {
        EntityId = entityId;
        Def = def;
        Context = context;
    }

    public ulong EntityId { get; }
    public RegisterAbilityTriggerCommandDef Def { get; }
    public Context Context { get; }

    public bool Matches(AbilityTriggerEvent triggerEvent, in AbilityTriggerArgs args)
    {
        return Def.Event == triggerEvent
               && (Def.DamageType is not { } damageType || damageType == args.DamageType)
               && (Def.DamageOrigin is not { } origin || origin == args.Origin)
               && (Def.Critical is not { } critical || critical == args.Critical)
               && (Def.Headshot is not { } headshot || headshot == args.Headshot)
               && (Def.Ultimate is not { } ultimate || ultimate == args.Ultimate);
    }
}
