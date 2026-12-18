#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using GameServer.StaticDB;
using Serilog;
using Shared.Collision.Utilities;

namespace GameServer.Systems.Ai;

/// <summary>
///     What a monster's model is animated for, read from its anim network in the assetdb. The chain is monster →
///     battleframe visual group → animnetwork id, which names an .anmd (anim metadata XML), and
///     <c>dbvisualrecords::AnetAnmdDeps</c> gives the Morpheme .anet binary behind it.
///     <list type="bullet">
///         <item>
///             Emotes: the client plays an emote by entering the anim network state named after it
///             (<c>dbcharacter::EmoteRecord.name</c>) under <c>Root|[Unmounted|]Full_Body|Emote</c>; a model whose network
///             has no such state shows nothing. The node paths are read straight out of the .anet.
///         </item>
///         <item>Speeds: the .anmd root carries the walk_speed / run_speed / sprint_speed the gaits are animated for.</item>
///     </list>
/// </summary>
/// <remarks>
///     The 1962 server set any emote on any pet regardless (replay46 has a hologram pet "waving" with a network that
///     has no Emote state at all), so emote answers here are stricter than the original: they skip what clients never showed.
/// </remarks>
public sealed partial class PetAnimations
{
    /// <summary>
    ///     The <c>dbcharacter::EmoteRecord.flags</c> bit of emotes that play once (roar, wave, cheer, no, laugh...: 0x23);
    ///     without it the emote loops until the player stops it (dance, salute, sit, sleep, hug: 0x22, 0x20, 0xA2...). In
    ///     the 1962 replays players stopped 80-100% of the latter, and next to none of the former, explicitly.
    /// </summary>
    public const uint OneShotFlag = 0x01;

    /// <summary>
    ///     The <c>dbcharacter::EmoteRecord.flags</c> bit every player emote has; NPC-only idles (npc_calm, wait, growl,
    ///     Eat: 0x0) lack it, and for those <see cref="OneShotFlag" /> means nothing.
    /// </summary>
    public const uint PlayerFlag = 0x20;

    private static readonly IReadOnlySet<string> _none = new HashSet<string>();

    private readonly string _assetRoot;
    private readonly HashSet<string> _folders;
    private readonly ConcurrentDictionary<uint, IReadOnlySet<string>> _emotesByMonster = new();
    private readonly ConcurrentDictionary<uint, IReadOnlySet<string>> _loopsByMonster = new();
    private readonly ConcurrentDictionary<uint, (IReadOnlySet<string> Emotes, IReadOnlySet<string> Loops)> _emotesByAnet = new();
    private readonly ConcurrentDictionary<uint, PetSpeeds?> _speedsByMonster = new();
    private readonly ILogger _logger = Log.ForContext<PetAnimations>();

    public PetAnimations(string assetRoot)
    {
        _assetRoot = assetRoot;
        _folders = Directory.Exists(assetRoot) ? new HashSet<string>(AssetPathResolver.ScanAvailableFolders(assetRoot)) : [];
    }

    /// <summary>The emote state names under <c>Full_Body|Emote</c> in an anim network binary.</summary>
    /// <param name="anet">The .anet file's bytes.</param>
    /// <returns>The emote names, case-insensitive.</returns>
    public static IReadOnlySet<string> ReadEmoteStates(ReadOnlySpan<byte> anet)
    {
        // Latin1 maps every byte to one char, so the binary's ASCII node paths come through unchanged.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in EmoteNodeRegex().Matches(Encoding.Latin1.GetString(anet)))
        {
            names.Add(match.Groups[1].Value);
        }

        return names;
    }

    /// <summary>
    ///     The looping emotes in an anim network binary: those whose state has a <c>Loop</c> child (growl:
    ///     Intro + Loop) rather than a single clip (roar: Emote_Roar_AN). A looping emote plays until it is stopped, a
    ///     one-shot ends by itself.
    /// </summary>
    /// <param name="anet">The .anet file's bytes.</param>
    /// <returns>The looping emote names, case-insensitive.</returns>
    public static IReadOnlySet<string> ReadLoopingEmotes(ReadOnlySpan<byte> anet)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in LoopNodeRegex().Matches(Encoding.Latin1.GetString(anet)))
        {
            names.Add(match.Groups[1].Value);
        }

        return names;
    }

    /// <summary>The gait speeds in an .anmd's root element.</summary>
    /// <param name="anmd">The .anmd XML text.</param>
    /// <returns>The speeds, or null when the file names none.</returns>
    public static PetSpeeds? ReadSpeeds(string anmd)
    {
        float Attribute(string name)
        {
            var match = Regex.Match(anmd, $@"\b{name}=""([0-9.]+)""");
            return match.Success && float.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0f;
        }

        // Only the root element's attributes: the rest of the file is events.
        var end = anmd.IndexOf('>');
        anmd = end > 0 ? anmd[..end] : anmd;
        float walk = Attribute("walk_speed"), run = Attribute("run_speed"), sprint = Attribute("sprint_speed");
        return walk <= 0f && run <= 0f && sprint <= 0f ? null : PetSpeeds.From(walk, run, sprint);
    }

    /// <summary>Whether the monster's model has an anim network state for the emote.</summary>
    /// <param name="monsterId">The monster (character type) id.</param>
    /// <param name="emoteId">The <c>dbcharacter::EmoteRecord</c> id.</param>
    /// <returns>True when the emote would play on the model.</returns>
    public bool CanPlay(uint monsterId, uint emoteId)
    {
        return SDBInterface.GetEmote(emoteId) is { Name: { Length: > 0 } name } && EmotesOf(monsterId).Contains(name);
    }

    /// <summary>The emote states of the monster's anim networks.</summary>
    /// <param name="monsterId">The monster (character type) id.</param>
    /// <returns>The emote names, case-insensitive; empty when unknown.</returns>
    public IReadOnlySet<string> EmotesOf(uint monsterId) => _emotesByMonster.GetOrAdd(monsterId, ResolveEmotes);

    /// <summary>
    ///     Whether the emote loops (plays until stopped) rather than ending by itself: a player emote that players loop
    ///     too (<see cref="PlayerFlag" /> without <see cref="OneShotFlag" />), or one the monster's model plays as
    ///     Intro + Loop.
    ///     Most models play a looping emote like dance as a single repeating clip, so the model alone misses it.
    /// </summary>
    /// <param name="monsterId">The monster (character type) id.</param>
    /// <param name="emoteId">The <c>dbcharacter::EmoteRecord</c> id.</param>
    /// <returns>True for a looping emote.</returns>
    public bool Loops(uint monsterId, uint emoteId)
    {
        return SDBInterface.GetEmote(emoteId) is { Name: { Length: > 0 } name } emote
               && (((emote.Flags & PlayerFlag) != 0 && (emote.Flags & OneShotFlag) == 0) || _loopsByMonster.GetOrAdd(monsterId, ResolveLoops).Contains(name));
    }

    /// <summary>The speeds the monster's model is animated for.</summary>
    /// <param name="monsterId">The monster (character type) id.</param>
    /// <returns>The speeds, or null when its anim metadata names none.</returns>
    public PetSpeeds? SpeedsOf(uint monsterId) => _speedsByMonster.GetOrAdd(monsterId, ResolveSpeeds);

    [GeneratedRegex(@"\|Full_Body\|Emote\|([A-Za-z0-9_]+)")]
    private static partial Regex EmoteNodeRegex();

    [GeneratedRegex(@"\|Full_Body\|Emote\|([A-Za-z0-9_]+)\|Loop(?![A-Za-z0-9_])")]
    private static partial Regex LoopNodeRegex();

    private static IEnumerable<uint> AnimNetworks(uint monsterId)
    {
        if (SDBInterface.GetMonster(monsterId) is not { } monster
            || SDBInterface.GetBattleframe(monster.ChassisId) is not { } battleframe
            || SDBInterface.GetBattleframeVisuals(battleframe.VisualGroup) is not { } visuals)
        {
            return [];
        }

        return visuals.Select(visual => visual.AnimnetworkId).Where(id => id != 0).Distinct();
    }

    private IReadOnlySet<string> ResolveEmotes(uint monsterId)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var anmd in AnimNetworks(monsterId))
        {
            foreach (var anet in SDBInterface.GetAnetsForAnmd(anmd) ?? [])
            {
                names.UnionWith(_emotesByAnet.GetOrAdd(anet, ReadAnet).Emotes);
            }
        }

        _logger.Debug("Monster {MonsterId} emotes: {Emotes}", monsterId, string.Join(",", names));
        return names;
    }

    private IReadOnlySet<string> ResolveLoops(uint monsterId)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var anmd in AnimNetworks(monsterId))
        {
            foreach (var anet in SDBInterface.GetAnetsForAnmd(anmd) ?? [])
            {
                names.UnionWith(_emotesByAnet.GetOrAdd(anet, ReadAnet).Loops);
            }
        }

        return names;
    }

    private PetSpeeds? ResolveSpeeds(uint monsterId)
    {
        foreach (var anmd in AnimNetworks(monsterId))
        {
            var path = AssetPathResolver.Resolve(_assetRoot, anmd.ToString("D8"), ".anmd", _folders);
            if (path == null)
            {
                continue;
            }

            try
            {
                if (ReadSpeeds(File.ReadAllText(path)) is { } speeds)
                {
                    _logger.Debug("Monster {MonsterId} gait speeds {Speeds}", monsterId, speeds);
                    return speeds;
                }
            }
            catch (IOException e)
            {
                _logger.Warning(e, "Could not read anim metadata {Path}", path);
            }
        }

        return null;
    }

    private (IReadOnlySet<string> Emotes, IReadOnlySet<string> Loops) ReadAnet(uint anetId)
    {
        var path = AssetPathResolver.Resolve(_assetRoot, anetId.ToString("D8"), ".anet", _folders);
        if (path == null)
        {
            _logger.Debug("Anim network {AnetId} not found in the assetdb", anetId);
            return (_none, _none);
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return (ReadEmoteStates(bytes), ReadLoopingEmotes(bytes));
        }
        catch (IOException e)
        {
            _logger.Warning(e, "Could not read anim network {Path}", path);
            return (_none, _none);
        }
    }
}
