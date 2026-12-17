namespace GameServer.StaticDB.Records.customdata;

/// <summary>
///     The client SDB has no parameters for this server-only command. These come from the replays, where a health or
///     ammo station drops its pickup effect when its cooldown's tag comes and shows it again when the tag goes.
/// </summary>
public record RegisterEffectTagTriggerCommandDef : ICommandDef
{
    public uint Id { get; set; }

    public uint TagId { get; set; }

    /// <summary>Fires when an effect with the tag goes, otherwise when one comes.</summary>
    public bool OnRemoved { get; set; }

    /// <summary>Applied unless the entity already has it.</summary>
    public uint? ApplyEffectId { get; set; }

    public uint? RemoveEffectId { get; set; }
}