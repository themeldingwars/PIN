#nullable enable
using System;
using System.Collections.Generic;

namespace GameServer.Systems.Ai.Behavior;

/// <summary>
///     Explicit mapping from the Monster table's opaque <c>*_instance_id</c> values to behavior definitions.
///     Based on family + weapon-profile analysis.
///
///     Precedence: a real (non-sentinel) text behavior always wins; the instance id is used only when the text column
///     is empty or is a sentinel (<c>_inst</c> / <c>_instattack</c> / <c>_instdefend</c>).
///     Mapped values reuse the same <c>Name(key=value,...)</c> format the text columns use, so they flow through the
///     existing parser/resolver. Values below are initial guesses keyed to each id's dominant family + weapon profile.
/// </summary>
public static class BehaviorInstanceMap
{
    // Behavior templates keyed to the dominant family + weapon profile of each instance id.
    private const string _rangedHumanoid = "Arch_MedRangedHumanoid_Base(triggerPullTime=1500,fireRestDuration=1000,combatDist=20)";
    private const string _rangedHeavy = "Arch_MedRangedHumanoid_Base(triggerPullTime=2000,fireRestDuration=1500,combatDist=25)";
    private const string _sniper = "Arch_Sniper_Base(triggerPullTime=2500,fireRestDuration=3000,combatDist=40)";
    private const string _rangedCreature = "Arch_MedRanged_Base(triggerPullTime=1500,fireRestDuration=1000,combatDist=15,moveChance=0)";
    // Spaced by their weapon's reach, the combat distance only caps it
    private const string _centauri = "Arch_MedRanged_Base(triggerPullTime=1500,fireRestDuration=1000,combatDist=25,moveChance=0)";
    private const string _meleeCreature = "Arch_FullbodyMelee_Base(combatDist=3)";
    private const string _meleeHumanoid = "Arch_AdditiveMelee_Base(combatDist=1)";
    private const string _idle = "Stand";
    private const string _escortDrone = "Follower";
    private const string _pet = "PassivePet";
    private const string _chosenShockTrooper = "Arch_MedRangedHumanoid_Base(triggerPullTime=1000,fireRestDuration=2850,shotInterval=125,combatDist=20)";
    private const string _chosenJuggernaut = "Arch_MedRangedHumanoid_Base(triggerPullTime=1600,fireRestDuration=2000,combatDist=30)";
    private const string _chosenAnnihilator = "Arch_MedRangedHumanoid_Base(triggerPullTime=1600,fireRestDuration=2900,combatDist=4)";
    private const string _chosenSiegebreaker = "Arch_MedRangedHumanoid_Base(triggerPullTime=1500,fireRestDuration=1500,combatDist=15,am1Id=38709,am1MinDist=1,am1MaxDist=6,am1Cooldown=8000,am1Chance=0.5,am1Facing=true)";
    private const string _chosenDefiler = "Arch_MedRangedHumanoid_Base(triggerPullTime=1500,fireRestDuration=1500,combatDist=25)";
    private const string _heavyGunner = "Arch_MedRangedHumanoid_Base(triggerPullTime=2200,fireRestDuration=1000,combatDist=25)";
    private const string _chosenFiend = "Arch_MedRangedHumanoid_Base(triggerPullTime=1000,fireRestDuration=2050,shotInterval=600,combatDist=20)";

    private static readonly Dictionary<uint, string> Definitions = new()
    {
        // Human / Chosen assault-rifle grunts (ranged).
        [274] = _chosenFiend,
        [262] = _chosenShockTrooper,
        [299] = _rangedHumanoid,
        [190] = _rangedHumanoid,
        [148] = _rangedHumanoid,
        [260] = _heavyGunner,
        [408] = _rangedHumanoid,
        [146] = _rangedHumanoid,
        [301] = _rangedHumanoid,
        [416] = _rangedHumanoid,
        [415] = _rangedHumanoid,
        [417] = _rangedHumanoid,
        [144] = _rangedHumanoid,
        [359] = _rangedHumanoid,
        [447] = _rangedHumanoid,
        [449] = _rangedHumanoid,

        // Shielded / heavy (HMG) humanoids.
        [147] = _rangedHeavy,

        // Sniper rifles.
        [358] = _sniper,

        // Chosen elites.
        [223] = _chosenJuggernaut,
        [249] = _chosenAnnihilator,
        [234] = _chosenSiegebreaker,
        [525] = _chosenDefiler,

        // Ranged creatures / spitters (creature medium, giant spider, mosquito, aranha spit, hovering).
        [119] = _rangedCreature,
        // Centauri Ticks, Spitters, Tick Spinners and Shield Crawlers
        [334] = _centauri,
        [335] = _centauri,
        [337] = _centauri,
        [338] = _centauri,
        [141] = _rangedCreature,
        [128] = _rangedCreature,
        [317] = _rangedCreature,
        [377] = _rangedCreature,

        // Crash Down's Melding Carcass, Melding Culex, Melding Ultra Culex and Swamp Hisser, by their weapon types
        // 11952, 49 and 50, which the ranged creatures above use too.
        [393] = _rangedCreature,
        [351] = _rangedCreature,
        [429] = _rangedCreature,
        [173] = _rangedCreature,

        // Melee creatures (aranha, feral canine, giant beetle).
        [140] = _meleeCreature,
        [142] = _meleeCreature,
        [196] = _meleeCreature,
        [118] = _meleeCreature,
        [404] = _meleeCreature,

        // Aranha Workers and Soldiers bite with a 2.6 m melee weapon, the Giant Aranha spits at 20 m.
        [386] = "Arch_FullbodyMelee_Base(combatDist=2)",
        [319] = "Arch_FullbodyMelee_Base(combatDist=2)",
        [321] = _rangedCreature,

        // The Spitting Aranha's weapon fires every 100 ms while the trigger is held, so the ranged creature's 1.5 s pull
        // sprayed about 15 spits. It spits once and waits the 2.6 s of its weapon template (11952, one round a burst)
        // instead, a guess from the template, no recording shows a Spitting Aranha fire.
        [318] = "Arch_MedRanged_Base(singlePress=true,fireRestDuration=2600,combatDist=15,moveChance=0)",

        // Melee humanoids (Chosen melee).
        [472] = _meleeHumanoid,

        [405] = _escortDrone,
        [365] = _escortDrone,

        // Brontodons, their live behavior scripts are lost. All of them swing their melee weapon (its burst ability).
        // Young Brontodons only do that, Brontodons and Elders charge from a distance (Charge, 34924) and slam up close
        // (Over Head, 35193), the Herdmaster calls its herd (Herd Spawn, 35273) and throws rocks (34937). The attacks
        // follow the wiki and the replays, the timings are a guess.
        [425] = "Arch_FullbodyMelee_Base(combatDist=4)",
        [426] = "Arch_FullbodyMelee_Base(combatDist=5,am1Id=34924,am1Cooldown=15000,am1MinDist=12,am1MaxDist=30,am1Chance=0.5,am2Id=35193,am2Cooldown=10000,am2MaxDist=6,am2Chance=0.6)",
        [129] = "Arch_FullbodyMelee_Base(combatDist=5,am1Id=35273,am1Cooldown=60000,am1MaxDist=60,am2Id=34937,am2Cooldown=8000,am2MinDist=12,am2MaxDist=60,am2Chance=0.7)",

        // Cosmetic player pets: every monster on these ids is a faction 4 pet spawned by a pet item (Tiki, T.E.X.,
        // Tiny Tempest, the Pet Holograms on 250, Panda, Puppy, ...), so they all share the pet follow behavior.
        [224] = _pet,
        [225] = _pet,
        [226] = _pet,
        [227] = _pet,
        [250] = _pet,
        [275] = _pet,
        [476] = _pet,
        [508] = _pet,
        [509] = _pet,
        [511] = _pet,
        [512] = _pet,
        [513] = _pet,
        [514] = _pet,
        [516] = _pet,
        [517] = _pet,
        [518] = _pet,
        [520] = _pet,
        [524] = _pet,

        // Companion / drones / civilians (idle).
        [131] = _idle,
        [543] = _idle,
        [537] = _idle,
        [542] = _idle,
    };

    // Text placeholders that mean "the behavior comes from the instance id" rather than being a real behavior.
    private static readonly HashSet<string> _sentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "_inst",
        "_instattack",
        "_instdefend",
    };

    public static bool IsSentinel(string name) => _sentinels.Contains(name);

    public static bool TryGetDefinition(uint instanceId, out string definition) => Definitions.TryGetValue(instanceId, out definition!);

    /// <summary>
    ///     Resolves one behavior slot: the text column wins unless it is empty or a sentinel, in which case the
    ///     instance id's mapped definition is used. Returns an empty <see cref="ParsedBehavior" /> when neither applies.
    /// </summary>
    /// <param name="text">The behavior text column, or null.</param>
    /// <param name="instanceId">The behavior instance id whose mapped definition is the fallback.</param>
    /// <returns>The resolved behavior, or an empty <see cref="ParsedBehavior" /> when neither source applies.</returns>
    public static ParsedBehavior Resolve(string? text, uint instanceId)
    {
        var parsed = BehaviorParser.Parse(text);
        if (!parsed.IsEmpty && !IsSentinel(parsed.Name))
        {
            return parsed;
        }

        if (instanceId != 0 && Definitions.TryGetValue(instanceId, out var definition))
        {
            return BehaviorParser.Parse(definition);
        }

        // Empty text, or a sentinel with no mapping: treat the slot as absent (unknown instances stay inert).
        return ParsedBehavior.Empty;
    }
}
