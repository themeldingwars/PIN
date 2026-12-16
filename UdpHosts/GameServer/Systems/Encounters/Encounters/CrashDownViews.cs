using Aero.Gen;
using Aero.Gen.Attributes;
using static Aero.Gen.Attributes.AeroIfAttribute;

// Not under GameServer: the generated code names types fully qualified, and there GameServer resolves to the class.
namespace EncounterViews
{
    // The HUD views of Crash Down as the 1.6 server sent them (replay 2016-01-29 Gnubee10, build 1934). The field order is
    // the wire order of the header, don't reorder. The arc view is the 48 field variant of "arc", the 1962 ArcView in
    // AeroMessages only has the five fields of the smallest one.

    // Copies of AeroMessages' EntityId and Timer: Aero.Gen can't size blocks from another assembly. The name suffixes
    // give the header type codes 2 and 7.
    [AeroBlock]
    public struct HudEntityId
    {
        public ulong Backing;
    }

    [AeroBlock]
    public struct HudTimer
    {
        public AeroMessages.GSS.Timer.TimerState State;

        [AeroIf(nameof(State), Ops.DoesntHaveFlag, AeroMessages.GSS.Timer.TimerState.Paused)]
        public ulong Micro;

        [AeroIf(nameof(State), Ops.HasFlag, AeroMessages.GSS.Timer.TimerState.Paused)]
        public float Seconds;
    }

    [Aero(AeroGenTypes.View)]
    [AeroEncounter("arc")]
    public partial class CrashDownArcView
    {
        private ushort player_initiated;
        private uint arc_name;
        private uint activity_string;
        private ushort activity_visible;
        private short obj_1_counter;
        private short obj_1_goal;
        private uint obj_1_append;
        private ushort obj_1_visible;
        private short obj_2_counter;
        private short obj_2_goal;
        private uint obj_2_append;
        private ushort obj_2_visible;
        private short obj_3_counter;
        private short obj_3_goal;
        private uint obj_3_append;
        private ushort obj_3_visible;
        private short obj_4_counter;
        private short obj_4_goal;
        private uint obj_4_append;
        private ushort obj_4_visible;
        private short obj_5_counter;
        private short obj_5_goal;
        private uint obj_5_append;
        private ushort obj_5_visible;
        private short obj_6_counter;
        private short obj_6_goal;
        private uint obj_6_append;
        private ushort obj_6_visible;
        [AeroNullable] private HudEntityId healthbar_1;
        private ushort healthbar_1_visible;
        [AeroNullable] private HudEntityId healthbar_2;
        private ushort healthbar_2_visible;
        [AeroNullable] private HudEntityId healthbar_3;
        private ushort healthbar_3_visible;
        [AeroNullable] private HudEntityId healthbar_4;
        private ushort healthbar_4_visible;
        [AeroNullable] private HudTimer objective_timer;
        private ushort timer_visible;
        private ushort activity_strikethru;
        private ushort obj_1_strikethru;
        private ushort obj_2_strikethru;
        private ushort obj_3_strikethru;
        private ushort obj_4_strikethru;
        private ushort obj_5_strikethru;
        private ushort obj_6_strikethru;
        private short progress_bar_percent;
        private uint progress_bar_name;
        private ushort progress_bar_visible;
    }

    /// <summary>
    /// The big timer while the charge arms, labelled "Defend the Dropship"
    /// </summary>
    [Aero(AeroGenTypes.View)]
    [AeroEncounter("phase_one_timer")]
    public partial class CrashDownPhaseOneTimerView
    {
        [AeroNullable] private HudTimer hudtimer_timer;
        private uint hudtimer_label;
    }

    /// <summary>
    /// The big timer until the Darkslip arrives, labelled "Time Remaining"
    /// </summary>
    [Aero(AeroGenTypes.View)]
    [AeroEncounter("phase_two_timer")]
    public partial class CrashDownPhaseTwoTimerView
    {
        [AeroNullable] private HudTimer hudtimer_timer;
        private uint hudtimer_label;
    }

    /// <summary>
    /// The big timer until Oilspill takes off, labelled "Dropship Leaves in:"
    /// </summary>
    [Aero(AeroGenTypes.View)]
    [AeroEncounter("outro_timer")]
    public partial class CrashDownOutroTimerView
    {
        [AeroNullable] private HudTimer hudtimer_timer;
        private uint hudtimer_label;
    }
}
