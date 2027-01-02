using AeroMessages.GSS.Character.Event;
using GameServer.Entities;
using GameServer.Entities.Carryable;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.Protocol;
using GameServer.Systems.Encounters;
using Serilog;

namespace GameServer.Systems.Aptitude.Commands.Interaction;

public class EndInteractionCommand : ICommand
{
    protected readonly ILogger Logger = Log.ForContext<BeginInteractionCommand>();
    private const ulong _releaseToleranceMs = 200;

    public EndInteractionCommand(uint id)
    {
        Id = id;
    }

    public uint Id { get; set; }

    public void Execute(Context context, ref CommandResult result)
    {
        if (context.Self is not CharacterEntity character || character.InteractionTarget == null)
        {
            Logger.Warning("{Command} {CommandId} Called with bad state. Target Count: {TargetCount}, Self {Self}, InteractionTarget {InteractionTarget}",  nameof(EndInteractionCommand), Id, context.Targets.Count, context.Self, ((CharacterEntity)context.Self).InteractionTarget);
            result.SetFail(StatusCode.PINError);
            return;
        }

        var source = (CharacterEntity)context.Self;
        var interactionEntity = (BaseEntity)source.InteractionTarget;
        var elapsedMs = context.Shard.CurrentTimeLong - source.InteractionStartedAt;
        source.SetInteractionTarget(null);

        // The target can stop offering it during the hold, like a downed player who bled out. Kept in a variable, as
        // completing a revive takes it off the target
        var interaction = interactionEntity.Interaction;
        if (interaction == null)
        {
            result.SetPass();
            return;
        }

        // Ended before the interaction took as long as its target asks for: cancelled, not completed.
        // The client times the hold itself, so a release right at the end may arrive a little early.
        if (elapsedMs + _releaseToleranceMs < interaction.DurationMs)
        {
            result.SetPass();
            return;
        }

        if (character is { IsPlayerControlled: true })
        {
            var message = new InteractionCompleted { Percent = 100 };
            character.Player.NetChannels[ChannelType.ReliableGss].SendMessage(message, character.EntityId);
        }

        if (interaction.Type == InteractionType.Revive && interactionEntity is CharacterEntity downed && downed.CanBeInteractedBy(character))
        {
            context.Shard.CharacterLifecycle.TryRevive(downed, character);
        }

        if (interactionEntity is CarryableEntity carryable)
        {
            context.Shard.Carryables.TryPickup(character, carryable);
        }

        if (interactionEntity.Encounter is { Instance: IInteractionHandler encounter })
        {
            encounter.OnInteraction(character, interactionEntity);
        }

        if (interactionEntity.Encounter is { SpawnDef: { } spawnData })
        {
            context.Shard.EncounterMan.Factory.SpawnEncounter(spawnData, character);
        }

        if (interaction.LeaderboardId != 0)
        {
            character.OpenLeaderboard(interaction.LeaderboardId);
        }

        if (interaction.VendorId != 0 && character.IsPlayerControlled)
        {
            character.OpenVendor(interaction.VendorId, interactionEntity.AeroEntityId.Backing);
        }

        var abilityId = interaction.CompletedAbilityId;
        if (abilityId != 0)
        {
                context.Shard.Abilities.HandleActivateAbility(
                    context.Shard,
                    (IAptitudeTarget)interactionEntity,
                    abilityId,
                    context.Shard.CurrentTime,
                    new AptitudeTargets(character),
                    context.ExecutionId);
        }

        if (interactionEntity is DeployableEntity deployable && character.IsPlayerControlled)
        {
            ZoneTransfer.BoardTransitDropship(character.Player, deployable.Type);
        }

        var interactionType = interaction.Type;

            // if (hack is DeployableEntity { Turret: not null } deployable)
            // {
            //     var character = initiator as CharacterEntity;
            //
            //     deployable.Turret.SetControllingPlayer(character.Player);
            // }
        if (interactionType == InteractionType.Vehicle && interactionEntity is VehicleEntity vehicle)
        {
            vehicle.AddOccupant(character);
        }

        result.SetPass();
        return;
    }
}