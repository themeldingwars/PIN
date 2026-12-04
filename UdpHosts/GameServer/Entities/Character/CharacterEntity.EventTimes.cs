namespace GameServer.Entities.Character;

public sealed partial class CharacterEntity
{
    public uint? LastDamageTakenTime { get; private set; }

    public uint? LastJumpTime { get; private set; }

    public void RecordJump(uint time)
    {
        LastJumpTime = time;
    }
}
