using Shared.Content.Zones.Encounters;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

public abstract class CrashDownStage : MissionStage
{
    protected CrashDownStage(string name)
        : base(name)
    {
    }

    protected CrashDown CrashDown => (CrashDown)Mission;

    protected ZoneCrashDown Content => CrashDown.Content;
}
