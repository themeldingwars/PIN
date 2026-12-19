#nullable enable
using System.Linq;
using GameServer.Entities.Character;
using GameServer.Systems.Aptitude;

namespace GameServer.Systems.Ai;

/// <summary>
///     The Merch pet (monster 567, item "The Merch Leash" 76973) wears its owner's wealth: its mood follows the crystite
///     the owner holds, and a broke owner's Merch turns into the Flesh Reaper. Only the means are in the client data;
///     the rule was the original server's, and comes from the fan wiki:
///     <list type="table">
///         <item><term>Happy</term><description>5,000+ crystite</description></item>
///         <item><term>Sick</term><description>1,500 - 4,999</description></item>
///         <item><term>Angry</term><description>0 - 1,499 (and the Flesh Reaper look)</description></item>
///     </list>
///     The data's means: the Merch battleframe (76964) carries abilities Merch_AnimState1..5 (34839, 34841-34844), each
///     clearing the others (ability 34840) and applying effect 2694-2698, whose client chain sets the Pet_Merch anim
///     network's <c>State</c> control parameter to 1-5; Merch_AppearAsEvil / AppearAsGood (34849 / 34850) apply effect
///     2701 / 2702, which swaps in the Flesh Reaper's (monster 568) or the Merch's battleframe. The anim network has five
///     idle/run moods (Happy, Twitchy, Shivering, Tired, Angry). The replays fit the wiki: a Merch on State 1 + Good
///     (replay30/31), and one going from State 1 at spawn to State 5 + Evil 2 s later (replay77-79).
/// </summary>
/// <remarks>
///     Neither the order of the three middle states nor where Sick splits between them is recorded anywhere, so Sick is
///     cut into thirds here, going down from 2 to 4 as the crystite runs low.
/// </remarks>
public static class MerchMood
{
    public const uint MerchMonsterId = 567;

    /// <summary>The 1962 server set the mood about 2 s after the Merch came out (replay77).</summary>
    public const ulong FirstCheckMs = 2000;

    public const ulong CheckIntervalMs = 2000;

    public const uint HappyFrom = 5000;
    public const uint SickFrom = 1500;

    private const uint _firstStateEffect = 2694;
    private const uint _evilEffect = 2701;
    private const uint _appearAsEvilAbility = 34849;
    private const uint _appearAsGoodAbility = 34850;

    // Merch_AnimState1..5, by State value.
    private static readonly uint[] _stateAbilities = [0, 34839, 34841, 34842, 34843, 34844];

    /// <summary>The anim network <c>State</c>, 1 happiest - 5 angriest.</summary>
    public static byte StateFor(uint crystite)
    {
        if (crystite >= HappyFrom)
        {
            return 1;
        }

        if (crystite < SickFrom)
        {
            return 5;
        }

        const uint third = (HappyFrom - SickFrom) / 3;
        return crystite >= HappyFrom - third ? (byte)2 : crystite >= HappyFrom - (2 * third) ? (byte)3 : (byte)4;
    }

    public static bool IsEvil(byte state) => state == 5;

    public static uint StateAbility(byte state) => _stateAbilities[state];

    public static uint AppearanceAbility(bool evil) => evil ? _appearAsEvilAbility : _appearAsGoodAbility;

    public static string MoodName(byte state) => state switch { 1 => "happy", 5 => "angry", _ => "sick" };

    public static string Describe(byte state) => $"{MoodName(state)}, state {state}{(IsEvil(state) ? ", Flesh Reaper look" : string.Empty)}";

    /// <summary>The state a live Merch shows, read off its effects; 0 before the first one is set.</summary>
    public static byte ShownState(CharacterEntity merch)
    {
        return (byte)Enumerable.Range(1, 5).FirstOrDefault(state => merch.CountEffect(_firstStateEffect + (uint)state - 1) > 0);
    }

    public static bool LooksEvil(CharacterEntity merch) => merch.CountEffect(_evilEffect) > 0;

    public static string Rules =>
        $"Its mood follows its owner's crystite, checked every {CheckIntervalMs / 1000} s: {HappyFrom}+ happy (state 1), "
        + $"{SickFrom}-{HappyFrom - 1} sick (states 2-4, lower = sicker), under {SickFrom} angry (state 5) and turned into the Flesh Reaper.";
}
