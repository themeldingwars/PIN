using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.Content.Achievements;

/// <summary>A counter that has to reach a number.</summary>
public readonly record struct AchievementNeed(string Counter, uint Target);

/// <summary>An achievement of clientmissions::Mission and what it asks for.</summary>
public sealed record AchievementDef(uint Id, IReadOnlyList<AchievementNeed> Needs);

/// <summary>
///     The achievements the server counts towards. The SDB has their names, texts and points but not what completes
///     them, so the conditions here are read off the texts. The others are listed as not done.
/// </summary>
public static class AchievementCatalog
{
    public const string FrameLevel = "frame-level";
    public const string EliteRanks = "elite-ranks";
    public const string ChosenKills = "kills.chosen";
    public const string MeldingKills = "kills.melding";
    public const string GaeaKills = "kills.gaea";
    public const string ChosenOrMeldingKills = "kills.chosen-or-melding";
    public const string AranhaKills = "kills.aranha";
    public const string HisserKills = "kills.hisser";
    public const string ClawKills = "kills.claw";
    public const string KillBursts = "kill-bursts";
    public const string Revives = "revives";
    public const string DuelsWon = "duels-won";
    public const string LgvRaces = "lgv-races";
    public const string RentalCalldowns = "calldown.rental";
    public const string LgvCalldowns = "calldown.lgv";
    public const string MgvCalldowns = "calldown.mgv";
    public const string DropPods = "destroyed.drop-pod";
    public const string SurfaceDeposits = "destroyed.surface-deposit";
    public const string Warbringers = "destroyed.warbringer";
    public const string SupplyCanisters = "destroyed.supply-canister";

    public static readonly IReadOnlyList<AchievementDef> All =
    [
        Def(522, FrameLevel, 10),
        Def(524, FrameLevel, 20),
        Def(525, FrameLevel, 30),
        Def(526, FrameLevel, 40),
        Def(1024, FrameLevel, 45),

        // The two advanced battleframes of a class: Tigerclaw and Firecat, and so on
        Specialist(527, 76132, 76133),
        Specialist(528, 76335, 76336),
        Specialist(529, 76331, 76332),
        Specialist(530, 76338, 76337),
        Specialist(531, 76333, 76334),

        // Elite to Grossly Incandescent, over all battleframes together
        .. new uint[] { 1, 10, 50, 100, 150, 200, 300, 400, 500, 750, 1000 }.Select((ranks, i) => Def((uint)(906 + i), EliteRanks, ranks)),

        Def(175, ChosenKills, 1000),
        Def(281, MeldingKills, 2500),
        Def(284, GaeaKills, 2500),
        new(290, [new(GaeaKills, 10000), new(MeldingKills, 10000)]),
        Def(690, ChosenOrMeldingKills, 5000),
        Def(286, AranhaKills, 1500),
        Def(288, HisserKills, 1000),
        Def(289, ClawKills, 500),
        Def(343, KillBursts, 100),

        Def(227, Revives, 25),
        Def(225, DuelsWon, 100),
        Def(391, LgvRaces, 25),
        Def(535, RentalCalldowns, 1),
        Def(538, LgvCalldowns, 1),
        Def(541, MgvCalldowns, 1),

        Def(278, DropPods, 50),
        Def(342, SurfaceDeposits, 5),
        Def(341, SurfaceDeposits, 50),
        Def(382, Warbringers, 15),
        Def(691, SupplyCanisters, 1),
        .. new uint[] { 10, 25, 50, 100, 200, 500, 1000 }.Select((count, i) => Def((uint)(702 + i), SupplyCanisters, count)),
    ];

    private const uint _chosenFactionId = 2;
    private const uint _meldingFactionId = 6;
    private const uint _gaeaFactionId = 7;

    // dbcharacter::MonsterItemTags, the tags have no names so these are read from which monsters carry them
    private const uint _clawTag = 43;
    private const uint _aranhaTag = 61;
    private const uint _hisserTag = 63;
    private const uint _meldingTag = 64;
    private const uint _chosenTag = 71;

    // The level cap of 1.7, which "maximum level" is taken to mean
    private const uint _levelCap = 45;

    // The deployable types with these names
    private static readonly uint[] _dropPodTypes = [340, 404, 465, 1320, 1567, 1818, 1857, 1859, 1904, 2235, 3700];
    private static readonly uint[] _surfaceDepositTypes = [635, 636, 637, 638, 1854, 2348, 2378, 2461];
    private static readonly uint[] _warbringerTypes = [473, 933, 4300, 4306, 4307];
    private static readonly uint[] _supplyCanisterTypes = [2793, 2822, 4263];

    private static readonly ILookup<string, AchievementDef> _byCounter =
        All.SelectMany(def => def.Needs.Select(need => (need.Counter, Def: def))).ToLookup(pair => pair.Counter, pair => pair.Def);

    public static string FrameLevelOf(uint chassisId) => $"{FrameLevel}.{chassisId}";

    /// <summary>The achievements that read a counter.</summary>
    public static IEnumerable<AchievementDef> Reading(string counter) => _byCounter[counter];

    /// <summary>The counters a killed monster counts for, by its faction and its item tags.</summary>
    public static IEnumerable<string> KillCounters(uint factionId, IReadOnlyCollection<uint> tags)
    {
        var chosen = factionId == _chosenFactionId || tags.Contains(_chosenTag);
        var melding = factionId == _meldingFactionId || tags.Contains(_meldingTag);

        if (chosen)
        {
            yield return ChosenKills;
        }

        if (melding)
        {
            yield return MeldingKills;
        }

        if (chosen || melding)
        {
            yield return ChosenOrMeldingKills;
        }

        if (factionId == _gaeaFactionId)
        {
            yield return GaeaKills;
        }

        if (tags.Contains(_aranhaTag))
        {
            yield return AranhaKills;
        }

        if (tags.Contains(_hisserTag))
        {
            yield return HisserKills;
        }

        if (tags.Contains(_clawTag))
        {
            yield return ClawKills;
        }
    }

    /// <summary>The counter a destroyed deployable counts for, or null.</summary>
    public static string? DeployableCounter(uint deployableType)
    {
        if (_dropPodTypes.Contains(deployableType))
        {
            return DropPods;
        }

        if (_surfaceDepositTypes.Contains(deployableType))
        {
            return SurfaceDeposits;
        }

        if (_warbringerTypes.Contains(deployableType))
        {
            return Warbringers;
        }

        return _supplyCanisterTypes.Contains(deployableType) ? SupplyCanisters : null;
    }

    private static AchievementDef Def(uint id, string counter, uint target) => new(id, [new(counter, target)]);

    private static AchievementDef Specialist(uint id, uint firstChassisId, uint secondChassisId)
        => new(id, [new(FrameLevelOf(firstChassisId), _levelCap), new(FrameLevelOf(secondChassisId), _levelCap)]);
}
