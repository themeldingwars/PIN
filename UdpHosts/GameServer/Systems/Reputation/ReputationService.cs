using System.Linq;
using GameServer.Entities;
using GameServer.Entities.Character;
using GameServer.Entities.Deployable;
using GameServer.Entities.Turret;
using GameServer.Entities.Vehicle;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.Systems.CharacterLifecycle;
using GameServer.Systems.SystemEvents;
using Serilog;
using Shared.Content.Progression;

namespace GameServer.Systems.Reputation;

/// <summary>
///     Faction reputation: standings run between the limits of dbcharacter::Faction, a share of every change goes on to
///     allied and enemy factions, and like on the live servers the client hears of changes in batches.
/// </summary>
public class ReputationService
{
    public const ulong BatchIntervalMs = 20_000;

    // Wildlife doesn't keep a score
    private const uint _wildlifeFactionId = 5;

    private static readonly ILogger _logger = Log.ForContext<ReputationService>();

    private readonly IShard _shard;
    private ulong _nextBatchAt;

    public ReputationService(IShard shard, IEventBus eventBus)
    {
        _shard = shard;
        eventBus.Subscribe<CharacterDiedEvent>(OnCharacterDied);
    }

    /// <summary>
    ///     Adds (or, when negative, removes) reputation and hands the share of allied and enemy factions on. Gains are
    ///     scaled by the character's reputation modifiers.
    /// </summary>
    public void Add(INetworkPlayer player, uint factionId, int points)
    {
        var faction = SDBInterface.GetFaction(factionId);

        if (faction == null || player?.Reputation == null || points == 0)
        {
            return;
        }

        if (points > 0)
        {
            points = (int)(points * GetBoost(player.CharacterEntity));
        }

        player.Reputation.Add(faction, points);

        // One step only, or allies would feed each other forever
        var alliances = SDBInterface.GetFactionRelations()
                                    .Select(r => new FactionAlliance(r.FactionA, r.FactionB, r.ReputationAlliance, r.HostilityBidirectional == 1));

        foreach (var (other, factor) in ReputationRules.Shares(factionId, alliances))
        {
            if (SDBInterface.GetFaction(other) is { } ally)
            {
                player.Reputation.AddShare(ally, points * factor);
            }
        }
    }

    /// <summary>Sends every standing when a client has loaded in.</summary>
    public void SendSnapshot(INetworkPlayer player)
    {
        player.NetChannels[ChannelType.ReliableGss].SendMessage(player.Reputation.BuildSnapshot(), player.CharacterEntity.EntityId);
    }

    /// <summary>Tells the clients what changed and saves it, once every <see cref="BatchIntervalMs"/>.</summary>
    public void Tick(ulong currentTime)
    {
        if (currentTime < _nextBatchAt)
        {
            return;
        }

        _nextBatchAt = currentTime + BatchIntervalMs;

        foreach (var player in _shard.Clients.Values)
        {
            if (player.CharacterEntity == null || player.Reputation == null || player.Status != IPlayer.PlayerStatus.Playing)
            {
                continue;
            }

            if (player.Reputation.TakeChanges() is { } changes)
            {
                player.NetChannels[ChannelType.ReliableGss].SendMessage(changes, player.CharacterEntity.EntityId);
            }

            player.Reputation.Save(player);
        }
    }

    private static float GetBoost(CharacterEntity character)
    {
        var controller = character?.Character_BaseController;

        if (controller == null)
        {
            return 1.0f;
        }

        return controller.ReputationBoostModifierProp.StatValue
               * controller.ReputationPermanentModifierProp.StatValue
               * controller.ReputationZoneModifierProp.StatValue
               * controller.ReputationVipModifierProp.StatValue
               * controller.ReputationEventModifierProp.StatValue;
    }

    private static INetworkPlayer ResolveKiller(IEntity source)
    {
        return source switch
        {
            CharacterEntity character when character.IsPlayerControlled => character.Player,
            VehicleEntity vehicle when vehicle.IsPlayerControlled => vehicle.ControllingPlayer,
            TurretEntity turret when turret.IsPlayerControlled => turret.ControllingPlayer,
            DeployableEntity deployable => deployable.IsPlayerOwned ? deployable.Player : deployable.Owner?.Player,
            _ => null,
        };
    }

    // Killing a member of a faction that is hostile by default costs reputation with it
    private void OnCharacterDied(CharacterDiedEvent evt)
    {
        var victim = evt.Target;

        if (victim.IsPlayerControlled || ResolveKiller(evt.Source) is not { } player)
        {
            return;
        }

        var monster = SDBInterface.GetMonster(victim.StaticInfo.CharacterTypeId);
        var faction = monster == null ? null : SDBInterface.GetFaction(monster.FactionId);

        if (faction == null || faction.Id == _wildlifeFactionId || faction.DefaultStance >= 0)
        {
            return;
        }

        var penalty = ReputationRules.KillPenalty(victim.Level);
        _logger.Debug("{Player} killed {Victim}, {Points} reputation with faction {Faction}", player.CharacterEntity, victim, -penalty, faction.Id);
        Add(player, faction.Id, -penalty);
    }
}
