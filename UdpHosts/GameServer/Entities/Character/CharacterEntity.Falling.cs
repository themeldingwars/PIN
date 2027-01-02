using Shared.Content.Movement;

namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    public FallTracker Falls { get; } = new();

    /// <summary>The next landing hurts nothing, as the server moved the player or they rode something.</summary>
    public void ExcuseFall() => Falls.Excuse(Shard.CurrentTimeLong);
}
