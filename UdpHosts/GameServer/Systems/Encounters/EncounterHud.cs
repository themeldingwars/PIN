using System;
using System.Collections.Generic;
using System.Linq;
using Aero.Gen;
using AeroMessages.Common;
using AeroMessages.GSS.Generic;
using GameServer.Extensions;
using GameServer.Protocol;

namespace GameServer.Systems.Encounters;

/// <summary>
/// One encounter HUD view (EncounterUIScopeIn/Update/Out) kept in sync for a changing set of players. Players who
/// come in late get the whole current state, the others only the changes.
/// </summary>
public sealed class EncounterHud<TView>
    where TView : class, IAeroEncounter, new()
{
    private readonly IShard _shard;
    private readonly HashSet<INetworkPlayer> _viewers = [];

    // A fresh view packs every field, so _full is never cleared and always packs the whole state
    private readonly TView _full = new();
    private readonly TView _changes = new();

    public EncounterHud(IShard shard, ulong guid)
    {
        _shard = shard;
        Id = new EntityId { Backing = guid, ControllerId = Controller.Encounter };
        _changes.ClearViewChanges();
    }

    public EntityId Id { get; }

    public void Set(Action<TView> change)
    {
        change(_full);
        change(_changes);
    }

    /// <summary>
    /// Scopes the view in for new players, out for those gone, and sends what changed since the last call.
    /// </summary>
    public void Sync(IEnumerable<INetworkPlayer> players)
    {
        var wanted = players.ToHashSet();
        var gone = _viewers.Where(p => !wanted.Contains(p)).ToList();
        if (gone.Count > 0)
        {
            // A player who moved to another shard has a character of that shard by now and nothing to scope out here
            Send(gone.Where(p => p.AssignedShard == _shard), new EncounterUIScopeOut { EncounterId = Id });
            _viewers.ExceptWith(gone);
        }

        var size = _changes.GetPackedChangesSize();
        if (size > 0)
        {
            var changes = new byte[size];
            _changes.PackChanges(changes);
            if (_viewers.Count > 0)
            {
                Send(_viewers, new EncounterUIUpdate(size) { EncounterId = Id, ShadowFieldValues = changes, SinCardChanges = [] });
            }
        }

        var added = wanted.Where(p => !_viewers.Contains(p)).ToList();
        if (added.Count > 0)
        {
            var values = new byte[_full.GetPackedChangesSize()];
            _full.PackChanges(values, false);
            Send(added, new EncounterUIScopeIn(values.Length) { EncounterId = Id, Header = _full.GetHeader(), SinCard = [], SchemaVersion = 2, ShadowFieldValues = values });
            _viewers.UnionWith(added);
        }
    }

    public void Close() => Sync([]);

    private void Send(IEnumerable<INetworkPlayer> players, IAero message)
    {
        if (!WireIds.TryGetGssWireIds(message.GetType(), _shard.Settings.GssProtocolVersion, out var typecode, out var messageId) || messageId == 0)
        {
            return;
        }

        message.SerializeToMemory(out var data);
        foreach (var player in players)
        {
            if (player.CharacterEntity != null && player.CanReceiveGSS)
            {
                player.NetChannels[ChannelType.ReliableGss].SendGssMessage(player.CharacterEntity.EntityId, messageId, typecode, data.Span);
            }
        }
    }
}
