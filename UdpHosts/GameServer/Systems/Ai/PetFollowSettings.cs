#nullable enable
using GameServer.Systems.Ai.Behavior;

namespace GameServer.Systems.Ai;

/// <summary>The pace a following pet moves at.</summary>
public enum PetGait : byte
{
    Walk,
    Run,
    Sprint,
}

/// <summary>
///     How a pet trails its owner (world units, horizontal from the owner's ground position). A pet stays put anywhere
///     within <see cref="ResumeDistance" /> of its owner; once the owner gets farther it heads for a spot
///     <see cref="SlotDistance" /> from the owner on its own side, walking, running past <see cref="RunDistance" /> and
///     sprinting past <see cref="SprintDistance" />. The 1962 replays had pets jumping back to an owner that got 30-60 m
///     ahead, which <see cref="WarpDistance" /> does once the owner is on the ground again.
/// </summary>
/// <param name="SlotDistance">How far from the owner a following pet stops.</param>
/// <param name="ResumeDistance">A resting pet starts following again once the owner is farther than this.</param>
/// <param name="RunDistance">Farther than this the pet runs (and walks again a little closer).</param>
/// <param name="SprintDistance">Farther than this the pet sprints to catch up (and runs again a little closer).</param>
/// <param name="WarpDistance">Beyond this the pet is put back behind its grounded owner.</param>
public sealed record PetFollowSettings(
    float SlotDistance,
    float ResumeDistance,
    float RunDistance,
    float SprintDistance,
    float WarpDistance)
{
    public static readonly PetFollowSettings Default = new(3f, 7f, 9f, 16f, 40f);

    public static readonly PetFollowSettings Hologram = Default with { SlotDistance = 2f, ResumeDistance = 5f };

    /// <summary>How much closer than a threshold the pet has to get before it drops back to the slower gait.</summary>
    public const float GaitHysteresis = 2f;

    // Behavior instance ids of the Pet Hologram monsters (250 for the Chosen/Aero/... holograms, 275 Spirit of Flight).
    private const uint _hologramInstance = 250;
    private const uint _spiritOfFlightInstance = 275;

    /// <summary>
    ///     The settings for a pet: the hologram or default base, with any TestElfPet-style parameters the behavior
    ///     declares laid over it (maxDist is how far the owner may get before the pet follows, runToWalkDist /
    ///     walkToRunDist the run and sprint thresholds, despawnDist the warp distance).
    /// </summary>
    /// <param name="config">The pet's behavior configuration.</param>
    /// <returns>The follow settings for that pet.</returns>
    public static PetFollowSettings For(NpcBehaviorConfig config)
    {
        var baseSettings = config.BaseInstanceId is _hologramInstance or _spiritOfFlightInstance ? Hologram : Default;
        var p = config.BaseResolved.Pet;
        var settings = baseSettings with
        {
            ResumeDistance = p.MaxDist ?? baseSettings.ResumeDistance,
            RunDistance = p.RunToWalkDist ?? baseSettings.RunDistance,
            SprintDistance = p.WalkToRunDist ?? baseSettings.SprintDistance,
            WarpDistance = p.DespawnDist ?? baseSettings.WarpDistance,
        };

        // Keep the bands ordered whatever the data says: slot < resume <= run < sprint < warp.
        if (settings.ResumeDistance <= settings.SlotDistance)
        {
            settings = settings with { ResumeDistance = settings.SlotDistance + 2f };
        }

        if (settings.RunDistance < settings.ResumeDistance)
        {
            settings = settings with { RunDistance = settings.ResumeDistance };
        }

        if (settings.SprintDistance <= settings.RunDistance + GaitHysteresis)
        {
            settings = settings with { SprintDistance = settings.RunDistance + (2f * GaitHysteresis) };
        }

        if (settings.WarpDistance <= settings.SprintDistance)
        {
            settings = settings with { WarpDistance = settings.SprintDistance + 10f };
        }

        return settings;
    }

    /// <summary>The gait for a distance to the owner, with hysteresis so the pet doesn't flicker between two.</summary>
    /// <param name="current">The pet's gait now.</param>
    /// <param name="distance">The horizontal distance to the owner.</param>
    /// <returns>The gait from now on.</returns>
    public PetGait NextGait(PetGait current, float distance)
    {
        var target = distance > SprintDistance ? PetGait.Sprint : distance > RunDistance ? PetGait.Run : PetGait.Walk;
        if (target >= current)
        {
            return target;
        }

        // Slowing down: only once clearly inside the lower band.
        if (current == PetGait.Sprint && distance > SprintDistance - GaitHysteresis)
        {
            return PetGait.Sprint;
        }

        if (distance > RunDistance - GaitHysteresis)
        {
            return PetGait.Run;
        }

        return PetGait.Walk;
    }
}
