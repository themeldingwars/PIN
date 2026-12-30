using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using AeroMessages.Common;
using AeroMessages.GSS.Character.Controller;

namespace GameServer.Systems.Encounters;

/// <summary>
///     Personal map markers an encounter shows its players, the same ones for everyone. Players get them again only when
///     they changed.
/// </summary>
public sealed class EncounterMarkers
{
    private readonly IEncounter _encounter;
    private readonly List<(ushort Type, uint Title, Vector3 At)> _markers = [];
    private readonly List<ulong> _ids = [];
    private readonly Dictionary<INetworkPlayer, string> _shown = [];

    public EncounterMarkers(IEncounter encounter)
    {
        _encounter = encounter;
    }

    /// <param name="markers">dbencounterdata::MapMarkerInfo type, title text and position of each marker</param>
    public void Set(params (ushort Type, uint Title, Vector3 At)[] markers)
    {
        _markers.Clear();
        _markers.AddRange(markers);
    }

    public void Clear() => _markers.Clear();

    public void Sync(IReadOnlyCollection<INetworkPlayer> players)
    {
        var shard = _encounter.Shard;
        var key = string.Join(";", _markers.Select(m => $"{m.Type}/{m.Title}/{m.At.X:0}/{m.At.Y:0}/{m.At.Z:0}"));

        // A player who moved to another shard has a character of that shard by now, so only those still here are touched
        foreach (var gone in _shown.Keys.Where(p => !players.Contains(p)).ToList())
        {
            if (gone.AssignedShard == shard)
            {
                gone.CharacterEntity?.RemoveEncounterMapMarkers(_encounter.EntityId);
            }

            _shown.Remove(gone);
        }

        foreach (var player in players)
        {
            if (_shown.TryGetValue(player, out var shown) && shown == key)
            {
                continue;
            }

            var character = player.CharacterEntity;
            character.RemoveEncounterMapMarkers(_encounter.EntityId);
            for (var i = 0; i < _markers.Count; i++)
            {
                var (type, title, at) = _markers[i];
                character.AddMapMarker(_encounter.EntityId, new PersonalMapMarkerData
                {
                    MarkerType = type,
                    TitleId = title,
                    EncounterId = _encounter.AeroEntityId,
                    EncounterMarkerId = new EntityId { Backing = MarkerId(i), ControllerId = Controller.Generic },
                    HasDuration = 0,
                    Position = at,
                });
            }

            _shown[player] = key;
        }
    }

    // Guids of their own, the encounter's guid plus a counter could be the id of its HUD timers
    private ulong MarkerId(int slot)
    {
        while (_ids.Count <= slot)
        {
            _ids.Add(_encounter.Shard.GetNextGuid((byte)Controller.Generic));
        }

        return _ids[slot];
    }
}
