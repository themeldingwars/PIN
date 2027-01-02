using Aero.Protocol;
using AeroMessages.GSS.Character.Command;
using GameServer.Extensions;
using GameServer.Protocol;

namespace GameServer.Handlers.Gss.Character;

/// <summary>
///     Handlers for the character mission and marker controller view.
/// </summary>
[Typecode(GssCharacterView.MissionAndMarkerController)]
public static class Character_MissionAndMarkerController
{
    [MessageID(GssCharacterCommand.RequestAllAchievements)]
    public static void RequestAllAchievements(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        shard.Achievements.SendAll(client as INetworkPlayer);
    }

    [MessageID(GssCharacterCommand.RequestAchievementStatus)]
    public static void RequestAchievementStatus(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        var query = packet.Unpack<RequestAchievementStatus>();
        if (query != null)
        {
            shard.Achievements.SendStatus(client as INetworkPlayer, query.AchievementId);
        }
    }

    [MessageID(GssCharacterCommand.TryResumeTutorialChain)]
    public static void TryResumeTutorialChain(NetworkClient client, IShard shard, IPlayer player, ulong entityId, GamePacket packet)
    {
        // TODO: Implement
    }
}
