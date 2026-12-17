namespace GameServer.Systems.Aptitude.Commands.Requirement;

internal static class RequirementTime
{
    public static uint Reference(Context context, byte initTime)
    {
        return initTime != 0 && context.InitTime is { } init ? init : context.CurrentTime;
    }

    public static bool AtOrAfter(uint time, uint reference, int offset)
    {
        return ShardTime.AtOrAfter(time, (uint)(reference + offset));
    }
}
