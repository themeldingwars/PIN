using AeroMessages.GSS.Character.Command;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities;
using GameServer.Entities.Deployable;
using GameServer.Entities.Vehicle;
using GameServer.StaticDB.Records.customdata.Encounters;
using Shared.Content.Achievements;

namespace GameServer.Systems.Encounters.Encounters;

public class LgvRental : BaseEncounter, IDonationHandler, IExitAttachmentHandler, ICanTimeout, IParticipantLeftHandler
{
    public const uint TerminalTypeId = 2545;

    private const uint _queryType = 153;
    private const uint _queryPrompt = 423565;
    private const uint _rentCostInputId = 142;
    private const uint _optionRent = 291;
    private const uint _creditsSdbId = 30101;
    private const uint _rentCost = 5;
    private const ushort _rentalCobraR54 = 124;
    private const uint _menuTimeoutMs = 120_000;

    private ulong? _openQueryGuid;
    private VehicleEntity _vehicle;

    public LgvRental(IShard shard, ulong entityId, INetworkPlayer soloParticipant, LgvRentalDef data)
        : base(shard, entityId, soloParticipant)
    {
        Shard.EncounterMan.SetRemainingLifetime(this, _menuTimeoutMs);

        var uiQuery = new NewUiQuery()
        {
            QueryGuid = Shard.GetNextGuid(0),
            Type = _queryType,
            Prompt = _queryPrompt,
            Inputs = [new NewUiQueryInput() { Id = _rentCostInputId, Value = _rentCost }],
        };

        _openQueryGuid = uiQuery.QueryGuid;
        Shard.EncounterMan.SendUiQuery(uiQuery, soloParticipant, this);
    }

    public static void SetUpTerminal(DeployableEntity terminal)
    {
        terminal.Encounter = new EncounterComponent() { SpawnDef = new LgvRentalDef(), Events = EncounterComponent.Event.Interaction };
    }

    public void OnDonation(UiQueryResponse response, INetworkPlayer player)
    {
        if (player != SoloParticipant || _vehicle != null)
        {
            return;
        }

        // Answering closes the dialog on the client
        _openQueryGuid = null;

        if (response.SelectedOptionId != _optionRent)
        {
            OnFailure();
            return;
        }

        var character = player.CharacterEntity;
        if (character.AttachedToEntity != null)
        {
            player.SendDebugChat("You can't rent a vehicle while you are in one.");
            OnFailure();
            return;
        }

        if (!player.Inventory.ConsumeResource(_creditsSdbId, _rentCost))
        {
            player.SendDebugChat($"Renting a vehicle costs {_rentCost} credits.");
            OnFailure();
            return;
        }

        // Only the dialog times out. A rental lasts until the renter gets out or leaves the shard.
        Shard.EncounterMan.ClearRemainingLifetime(this);

        _vehicle = Shard.EntityMan.SpawnVehicle(_rentalCobraR54, character.Position, character.Orientation, character, true);
        Shard.Achievements.Count(player, AchievementCatalog.RentalCalldowns);
        _vehicle.Encounter = new EncounterComponent()
        {
            EncounterId = EntityId, Instance = this, Events = EncounterComponent.Event.ExitAttachment,
        };
    }

    public void OnExitAttachment(BaseEntity targetEntity, INetworkPlayer player)
    {
        if (targetEntity != _vehicle || player != SoloParticipant)
        {
            return;
        }

        _vehicle.Encounter.StopHandling(EncounterComponent.Event.ExitAttachment);
        RemoveVehicle(_vehicle);
        OnSuccess();
    }

    public void OnTimeOut()
    {
        if (_vehicle == null)
        {
            OnFailure();
        }
    }

    public void OnParticipantLeft(INetworkPlayer player)
    {
        if (player != SoloParticipant)
        {
            return;
        }

        // The client is gone, so there's no dialog left to close
        if (_openQueryGuid is { } queryGuid)
        {
            _openQueryGuid = null;
            Shard.EncounterMan.ForgetUiQuery(queryGuid);
        }

        if (_vehicle == null)
        {
            OnFailure();
            return;
        }

        _vehicle.Encounter.StopHandling(EncounterComponent.Event.ExitAttachment);
        RemoveVehicleOfLeftParticipant(_vehicle);
        OnSuccess();
    }

    public override void OnSuccess()
    {
        CloseQuery();
        base.OnSuccess();
    }

    public override void OnFailure()
    {
        CloseQuery();
        base.OnFailure();
    }

    private void CloseQuery()
    {
        if (_openQueryGuid is { } queryGuid)
        {
            _openQueryGuid = null;
            Shard.EncounterMan.CancelUiQuery(queryGuid, SoloParticipant);
        }
    }
}
