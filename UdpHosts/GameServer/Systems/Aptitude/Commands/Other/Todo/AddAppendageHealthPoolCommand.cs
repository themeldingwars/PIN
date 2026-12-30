using System.Linq;
using GameServer.Entities.Character;
using GameServer.StaticDB.Records.customdata;

namespace GameServer.Systems.Aptitude.Commands.Other;

public class AddAppendageHealthPoolCommand : Command, ICommand
{
    private AddAppendageHealthPoolCommandDef Params;

    public AddAppendageHealthPoolCommand(AddAppendageHealthPoolCommandDef par)
: base(par)
    {
        Params = par;
    }

    public override void Execute(Context context, ref CommandResult result)
    {
        if (Params?.DamageResponse is not { } damageResponse)
        {
            Logger.Debug("{Command} {CommandId} has no pool data, skipping", nameof(AddAppendageHealthPoolCommand), Params?.Id);
            return;
        }

        if (context.Self is not CharacterEntity character)
        {
            return;
        }

        var health = Params.HealthFromRegister ? (int)System.MathF.Round(context.Register)
            : Params.MaxHealthShare is { } share ? (int)System.MathF.Round(character.MaxHealth.Value * share)
            : 0;
        var source = context.Self.GetActiveEffects().FirstOrDefault(state => state != null && ReferenceEquals(state.Context, context));
        character.AddAppendagePool(new AppendagePool
        {
            CommandId = Params.Id,
            PoolId = Params.PoolId,
            Hardpoint = Params.Hardpoint ?? string.Empty,
            DamageResponse = damageResponse,
            MaxHealth = health,
            Health = health,
            DepletedEffect = Params.DepletedEffect,
            HitMaterial = Params.HitMaterial,
            Source = source,
        });
    }

    public override void Reset(Context context)
    {
        if (Params != null && context.Self is CharacterEntity character)
        {
            character.RemoveAppendagePool(Params.Id);
        }
    }
}
