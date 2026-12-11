using GameServer.StaticDB;

namespace GameServer.Systems.ProjectileSim;

public sealed record MissileHomingTuning(float ScaleX, float ScaleY, int Exponent, float ConstOffset, float TargetOffsetZ)
{
    public static MissileHomingTuning FromStaticDb()
    {
        return new MissileHomingTuning(
            SDBInterface.GetConsoleVariableFloat("missile.HomingScaleX", 4f),
            SDBInterface.GetConsoleVariableFloat("missile.HomingScaleY", 1f),
            (int)SDBInterface.GetConsoleVariableFloat("missile.HomingExponent", 1f),
            SDBInterface.GetConsoleVariableFloat("missile.HomingConstOffset", 0f),
            SDBInterface.GetConsoleVariableFloat("missile.HomingTargetOffsetZ", 1f));
    }
}
