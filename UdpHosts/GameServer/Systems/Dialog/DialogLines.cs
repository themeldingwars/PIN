using System;
using System.Collections.Generic;
using AeroMessages.GSS.Generic;
using GameServer.Protocol;

namespace GameServer.Systems.Dialog;

/// <summary>
///     Voiced lines of the SDB (dbdialogdata::DialogScript) the server plays on events. Only lines whose voice is in
///     the banks the Steam client installs are used: the others were streamed from dl.firefall.com and play muted.
/// </summary>
public static class DialogLines
{
    public static void Play(IShard shard, INetworkPlayer player, uint dialogId)
    {
        if (player?.CharacterEntity == null || dialogId == 0)
        {
            return;
        }

        player.NetChannels[ChannelType.ReliableGss].SendMessage(
            new PlayDialogScriptMessage { DialogId = dialogId, Speakers = [] },
            shard.InstanceId);
    }

    public static void PlayAll(IShard shard, IEnumerable<INetworkPlayer> players, uint dialogId)
    {
        foreach (var player in players)
        {
            Play(shard, player, dialogId);
        }
    }

    /// <summary>Drops the dialog from the client's queue and cuts it off when it's playing (GSS_Handle_StopDialogScriptMessage).</summary>
    public static void StopAll(IShard shard, IEnumerable<INetworkPlayer> players, uint dialogId)
    {
        foreach (var player in players)
        {
            if (player?.CharacterEntity != null)
            {
                player.NetChannels[ChannelType.ReliableGss].SendMessage(
                    new StopDialogScriptMessage { DialogId = dialogId, Unk2 = [], Interrupt = 1 },
                    shard.InstanceId);
            }
        }
    }
}
