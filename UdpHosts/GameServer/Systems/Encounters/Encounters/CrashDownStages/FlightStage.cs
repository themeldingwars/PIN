using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GameServer.Entities;

namespace GameServer.Systems.Encounters.Encounters.CrashDownStages;

/// <summary>Slingshot flies the squad in, everyone in the passenger seats.</summary>
public sealed class FlightStage : CrashDownStage
{
    private const ushort SlingshotShip = 91;    // Accord Armored Dropship
    private const uint ArcName = 211629;        // Accord Mission: Crash Down
    private const uint TextWaitLand = 735719;   // Wait to Land
    private const uint LineFlight = 20168;      // Slingshot: Melding transit complete...
    private const uint LineApproach = 20174;    // Slingshot: putting her down on the roof, 5 seconds until touchdown
    private const uint LineTouchdown = 20176;   // Slingshot: Touchdown, go, go, go!
    private const long SoundFlight = -3937286761;

    // The flight in took 73 s in the 1962 replay. The voice timings are from a 1.7 video.
    private const ulong FlightInMs = 73_000;
    private const ulong ApproachLeadMs = 23_000;

    // The Swamp Hissers came out at this point of the flight in the 1962 replay
    private const ulong HissersAtMs = 44_700;

    public FlightStage()
        : base("flight")
    {
    }

    public override void Enter()
    {
        var mission = CrashDown;
        mission.Arc.Set(v =>
        {
            v.arc_nameProp = ArcName;
            v.activity_stringProp = TextWaitLand;
            v.activity_visibleProp = 1;
        });

        // Slingshot is long gone by then, and boarding would take the squad back to the landing pad
        if (!mission.JumpingFromMidway)
        {
            Board();
        }

        mission.Later(HissersAtMs, mission.SpawnHissers);
        mission.Say(LineFlight, 2_000);
        mission.Sound(CrashDown.SoundStinger, 2_000);
        mission.Sound(SoundFlight, 2_500);
        mission.Say(LineApproach, FlightInMs - ApproachLeadMs);
        mission.Say(LineTouchdown, FlightInMs - 500);
    }

    public override void Tick()
    {
        if (CrashDown.Slingshot == null || Mission.StageTime >= FlightInMs)
        {
            Land();
        }
        else
        {
            BoardLateArrivals();
        }
    }

    public override bool Skip()
    {
        Land();
        return true;
    }

    private void Board()
    {
        var mission = CrashDown;
        var landing = Content.Landing?.Position ?? Vector3.Zero;
        List<Vector3> path = [.. Content.FlightIn.Select(p => p.Position), landing];
        mission.Slingshot = EncounterDropship.Spawn(mission.Shard, SlingshotShip, path[0], Content.Landing?.Orientation ?? Quaternion.Identity, CrashDown.StateParked, landingPose: true);
        if (mission.Slingshot == null)
        {
            return;
        }

        mission.Slingshot.Fly(path, mission.Now, FlightInMs, false);
        BoardLateArrivals();
    }

    // Players still streaming the zone when the flight started get in once they're in the world
    private void BoardLateArrivals()
    {
        var slingshot = CrashDown.Slingshot;
        foreach (var player in Mission.Participants.Where(p => p.CharacterEntity.Alive && !slingshot.Carries(p.CharacterEntity)).ToList())
        {
            if (slingshot.FreeSeats == 0)
            {
                break;
            }

            slingshot.Board(player);
        }
    }

    private void Land()
    {
        var mission = CrashDown;
        if (mission.Slingshot != null && Content.Landing != null)
        {
            // Parked, nobody gets back in, it flies off on its own later
            mission.Slingshot.Vehicle.Encounter = new EncounterComponent { EncounterId = mission.EntityId, Instance = mission };
            mission.Slingshot.Park(Content.Landing.Position, Content.Landing.Orientation, CrashDown.StateParked);
        }

        mission.Slingshot?.Unload(mission.Characters, EncounterPlacement.Walkable(mission.Shard, Content.Landing?.Position ?? Vector3.Zero));
        mission.GoTo<LocateStage>();
    }
}
