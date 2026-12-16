namespace GameServer.Systems.WeaponSim;

public class WeaponModeState
{
    public uint WeaponId;
    public string StateKey;

    public uint LastBurstTime;

    public float AccumulatedSpread;
    public float AccumulatedSpreadWhenReturnStarted;

    public float SpreadHeat;
    public float SpreadHeatWhenReturn;

    public uint LastRecoilUpdate;

    public MovementSpreadState Movement = new();

    public ushort CurrentMovementFlags { get => Movement.CurrentMovementFlags; set => Movement.CurrentMovementFlags = value; }

    public ushort PreviousMovementFlags { get => Movement.PreviousMovementFlags; set => Movement.PreviousMovementFlags = value; }

    public float AgilityTarget { get => Movement.AgilityTarget; set => Movement.AgilityTarget = value; }

    public float AgilityCurrent { get => Movement.AgilityCurrent; set => Movement.AgilityCurrent = value; }

    public uint AgilityLastTime { get => Movement.AgilityLastTime; set => Movement.AgilityLastTime = value; }

    public byte SpreadMovementState { get => Movement.SpreadMovementState; set => Movement.SpreadMovementState = value; }

    public byte OldSpreadMovementState { get => Movement.OldSpreadMovementState; set => Movement.OldSpreadMovementState = value; }

    public uint SpreadStateLastTime { get => Movement.SpreadStateLastTime; set => Movement.SpreadStateLastTime = value; }

    public float PreviousSpreadFloor { get => Movement.PreviousSpreadFloor; set => Movement.PreviousSpreadFloor = value; }
}

public class MovementSpreadState
{
    public ushort CurrentMovementFlags;
    public ushort PreviousMovementFlags;

    public float AgilityTarget = 1f;
    public float AgilityCurrent = 1f;
    public uint AgilityLastTime;

    public byte SpreadMovementState = 2;
    public byte OldSpreadMovementState;
    public uint SpreadStateLastTime;
    public float PreviousSpreadFloor;

    public WeaponProfile? AgilityProfile;

    public float Agility = 1f;
}
