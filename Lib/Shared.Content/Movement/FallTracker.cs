namespace Shared.Content.Movement;

/// <summary>What one movement report of a player says, as far as falling is concerned.</summary>
/// <param name="Airborne">The client's air timer says the feet are off the ground.</param>
/// <param name="DownSpeed">How fast the player moves down, in meters a second.</param>
/// <param name="JetsFiring">The jump jets are on.</param>
/// <param name="Gliding">The glider is out.</param>
/// <param name="InWater">The client reports water around the player.</param>
/// <param name="Riding">Sitting in or on something.</param>
/// <param name="Immune">An effect keeps the player from taking falling damage.</param>
public readonly record struct FallReport(bool Airborne, float DownSpeed, bool JetsFiring, bool Gliding, bool InWater, bool Riding, bool Immune);

/// <summary>
///     Follows one player from report to report and says how fast a landing was. A fall the server or a ride caused (a
///     teleport, appearing in the zone, getting out of a vehicle) is excused until the player has stood on the ground
///     again.
/// </summary>
public sealed class FallTracker
{
    // A report from before a move can still say "on the ground", so the excuse holds at least this long
    private const ulong GraceMs = 2000;

    // An ability that slams into the ground can end as it hits, and the last report in the air arrives after that without
    // the immunity. A fall from rest needs more than a second to hurt, so this excuses nothing else
    private const ulong ImmunityLastsMs = 1000;

    private FallReport _last;
    private bool _seen;
    private bool _airborne;
    private bool _excused;
    private ulong _graceUntil;
    private ulong _immuneUntil;

    /// <summary>Forgets the fall so far and excuses what comes next, up to the next landing.</summary>
    /// <param name="now">The server's time in milliseconds.</param>
    public void Excuse(ulong now)
    {
        _excused = true;
        _airborne = false;
        _graceUntil = now + GraceMs;
    }

    /// <summary>Takes one report.</summary>
    /// <param name="report">The movement report.</param>
    /// <param name="now">The server's time in milliseconds.</param>
    /// <returns>The downward speed of a landing that counts, null otherwise.</returns>
    public float? Report(FallReport report, ulong now)
    {
        if (!_seen)
        {
            _seen = true;
            Excuse(now);
        }

        if (report.Immune)
        {
            _immuneUntil = now + ImmunityLastsMs;
        }

        if (report.Riding)
        {
            Excuse(now);
            return null;
        }

        if (report.Airborne)
        {
            _airborne = true;
            _last = report;
            return null;
        }

        var fell = _airborne;
        _airborne = false;

        if (_excused)
        {
            _excused = now < _graceUntil;
            return null;
        }

        // Jets and a glider count as they were in the last report in the air or at the touchdown
        if (!fell || report.InWater || _last.JetsFiring || report.JetsFiring || _last.Gliding || report.Gliding || now < _immuneUntil)
        {
            return null;
        }

        return _last.DownSpeed;
    }
}
