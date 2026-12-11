using AeroMessages.GSS.Character.Command;
using AeroMessages.GSS.Character.Event;
using GameServer.Entities;
using GameServer.Entities.Vehicle;
using GameServer.StaticDB.Records.customdata.Encounters;

namespace GameServer.Systems.Encounters.Encounters;

public class LgvRental : BaseEncounter, IDonationHandler, IExitAttachmentHandler, ICanTimeout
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
    private const uint _rentalLifetimeMs = uint.MaxValue;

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

        Shard.EncounterMan.SendUiQuery(uiQuery, soloParticipant, this);
    }

    public void OnDonation(UiQueryResponse response, INetworkPlayer player)
    {
        if (player != SoloParticipant || _vehicle != null)
        {
            return;
        }

        var character = player.CharacterEntity;
        if (response.SelectedOptionId != _optionRent
            || character.AttachedToEntity != null
            || !player.Inventory.ConsumeResource(_creditsSdbId, _rentCost))
        {
            OnFailure();
            return;
        }

        Shard.EncounterMan.SetRemainingLifetime(this, _rentalLifetimeMs);

        _vehicle = Shard.EntityMan.SpawnVehicle(_rentalCobraR54, character.Position, character.Orientation, character, true);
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
}
