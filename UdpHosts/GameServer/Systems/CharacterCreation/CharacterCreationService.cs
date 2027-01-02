using System;
using AeroMessages.GSS.Character;
using AeroMessages.Matrix;
using GameServer.Data;
using GameServer.Entities.Character;
using GameServer.GRPC.EventHandlers;
using GameServer.Protocol;
using GameServer.Systems.SystemEvents;
using GameServer.Test;
using Serilog;
using ClientStatus = GameServer.Protocol.ClientStatus;

namespace GameServer.Systems.CharacterCreation;

public class CharacterCreationService
{
    private readonly IShard _shard;
    private readonly IEventBus _eventBus;
    private readonly ICharacterCreationRules _rules;
    private readonly ILogger _logger;

    public CharacterCreationService(IShard shard, IEventBus eventBus, ICharacterCreationRules rules)
    {
        _shard = shard;
        _eventBus = eventBus;
        _rules = rules;
        _logger = shard.Logger.ForContext<CharacterCreationService>();

        _eventBus.Subscribe<CharacterDataFetchedEvent>(OnCharacterDataFetched);
    }

    private void OnCharacterDataFetched(CharacterDataFetchedEvent evt)
    {
        try
        {
            CreateCharacter(evt);
        }
        catch (Exception e)
        {
            // The client would wait on the loading screen for good, and its character id would block every new login
            _logger.Error(e, "Couldn't create the character of socket {SocketId}", evt.Client.SocketId);
            if (evt.Client.Player.CharacterEntity is { } character)
            {
                // The next login builds a new body, this one would stay in the world as an invisible collider
                _shard.Physics.RemoveEntity(character);
                _shard.CharacterLifecycle.OnCharacterRemoved(character);
            }

            evt.Client.Player.CharacterEntity = null;
            LoginService.RefuseLogin(evt.Client);
        }
    }

    private void CreateCharacter(CharacterDataFetchedEvent evt)
    {
        var client = evt.Client;
        var player = client.Player;
        var data = evt.Data;
        var guid = player.CharacterId;

        // The client may have dropped, or moved on, while the character data was being fetched
        if (client.NetClientStatus is not (ClientStatus.Connected or ClientStatus.Idle) || !_shard.Clients.ContainsKey(client.SocketId))
        {
            _logger.Information("Discarding fetched character data for socket {SocketId} — the client is no longer on this shard.", client.SocketId);
            return;
        }

        player.PlayerId = (ulong)evt.AccountId;

        player.CharacterEntity = new CharacterEntity(_shard, guid);
        if (data.RedBeans is { Found: true } redBeans)
        {
            player.CharacterEntity.SetRedBeans(redBeans.Balance);
        }

        player.Inventory = new CharacterInventory(_shard, client, player.CharacterEntity);
        if (!player.Inventory.LoadRemote(data.Inventory))
        {
            player.Inventory.LoadHardcodedInventory();
        }

        player.Unlocks = new CharacterUnlocks(client, player.CharacterEntity, guid + (byte)GuidService.AdditionalTypes.Character);
        player.Unlocks.LoadRemote(data.Unlocks);
        player.Battleframes = new CharacterBattleframes(guid + (byte)GuidService.AdditionalTypes.Character);
        player.Battleframes.LoadRemote(data.Battleframes);
        player.CharacterEntity.Battleframes = player.Battleframes;
        player.Achievements = new CharacterAchievements(guid + (byte)GuidService.AdditionalTypes.Character);
        player.Achievements.LoadRemote(data.Achievements);
        player.Inventory.ApplyBattleframeBandwidth(player.Battleframes);

        int loadoutId;
        if (data.Character != null)
        {
            player.CharacterEntity.LoadRemote(data.Character);

            loadoutId = player.Inventory.GetLoadoutIdForChassis(data.Character.CharacterInfo.CurrentBattleframeSDBId);
            if (loadoutId == 0)
            {
                loadoutId = player.Inventory.GetAnyLoadoutId();
            }
        }
        else
        {
            player.CharacterEntity.Load(HardcodedCharacterData.FallbackData);
            loadoutId = player.Inventory.GetLoadoutIdForChassis(_rules.FallbackChassisId);
        }

        var loadoutRefData = player.Inventory.GetLoadoutReferenceData(loadoutId);
        var loadout = new CharacterLoadout(loadoutRefData);
        _shard.Admin.ApplyEquipmentOverrides((INetworkPlayer)player, loadout);
        player.Battleframes.ApplyFrameProgression(player.CharacterEntity, loadout.ChassisID);
        player.CharacterEntity.ApplyLoadout(loadout);

        // Collision data should have been initialized now, create physics representation
        _shard.Physics.CreateKineticEntity(player.CharacterEntity);

        player.CharacterEntity.SetControllingPlayer((INetworkPlayer)player);
        player.CharacterEntity.CanBleedout = true;
        _shard.CharacterLifecycle.OnCharacterCreated(player.CharacterEntity);
        player.CharacterEntity.SetCharacterState(CharacterStateData.CharacterStatus.Spawning, _shard.CurrentTime);
        player.Status = IPlayer.PlayerStatus.LoggedIn;

        // Currency owed while the character was away, such as red bean sale proceeds
        _ = WalletEventHandler.ClaimDeliveriesAsync((INetworkPlayer)player);

        _rules.OnCharacterCreated((INetworkPlayer)player, player.CharacterEntity);

        var zone = DataUtils.GetZone(_shard.ZoneId);

        // Moved from another shard on the same connection, the client is past the login
        if (evt.Arrival is { } arrival)
        {
            var networkPlayer = (INetworkPlayer)player;
            networkPlayer.ArrivalPosition = arrival;
            networkPlayer.FirstUpdateRequested = false;
            networkPlayer.SessionSaved = false;
            _logger.Information("Zone {ZoneId} at {Position}", zone.ID, arrival);
            networkPlayer.EnterZone(zone, 0, arrival);
            return;
        }

        var wel = new WelcomeToTheMatrix { PlayerID = player.PlayerId, Unk1 = [], Unk2 = [] };
        client.NetChannels[ChannelType.Matrix].SendMessage(wel);

        if (ZoneTransfer.ConsumeArrival(player.CharacterId) && zone.POIs.TryGetValue("transport", out var transport))
        {
            _logger.Information("Zone {ZoneId} at the transport", zone.ID);
            player.ArrivalPosition = transport;
            player.EnterZone(zone, 0, transport);
            return;
        }

        uint outpostId;
        if (data.Character != null)
        {
            outpostId = data.Character.CharacterInfo.LastZoneId == zone.ID
                            ? player.FindClosestAvailableOutpost(zone, data.Character.CharacterInfo.LastOutpostId)
                            : zone.DefaultOutpostId;
        }
        else
        {
            outpostId = zone.DefaultOutpostId;
        }

        _logger.Information("Zone {ZoneId} Outpost {OutpostId}", zone.ID, outpostId);

        player.EnterZone(zone, outpostId);
    }
}
