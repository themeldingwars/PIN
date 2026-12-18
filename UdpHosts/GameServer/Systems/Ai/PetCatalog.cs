#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using GameServer.Enums;
using GameServer.StaticDB;
using GameServer.Systems.Aptitude;

namespace GameServer.Systems.Ai;

/// <summary>A pet that can be summoned: the item that summons it (0 when only the ability is known), its ability and its monster.</summary>
/// <param name="Name">The name, from the comment of its NPCSpawn row (the server has no localized text).</param>
/// <param name="ItemId">The consumable pet item (type 7, subtype 89), or 0 when no item reaches the spawn.</param>
/// <param name="AbilityId">The ability the item runs.</param>
/// <param name="MonsterId">
///     The <c>dbcharacter::Monster</c> it spawns; 0 for a pet item whose NPCSpawn row has no monster in the
///     custom data yet (or whose chain reaches no NPCSpawn), which cannot be summoned.
/// </param>
/// <param name="NpcSpawnId">The NPCSpawn command that spawns it, 0 when the chain reaches none.</param>
public sealed record PetEntry(string Name, uint ItemId, uint AbilityId, uint MonsterId, uint NpcSpawnId)
{
    /// <summary>Whether summoning it spawns a pet.</summary>
    public bool CanSpawn => MonsterId != 0;
}

/// <summary>
///     Every pet in the data, found by following each pet item's ability chain (through nested chains and the effects it
///     applies or toggles) to the NPCSpawn command that spawns a pet monster. Pet spawns with an owner that no item
///     reaches are listed too, with their ability from the spawn row's comment. Built on first use.
/// </summary>
public static class PetCatalog
{
    /// <summary>The <c>dbitems::RootItem</c> subtype of pet items ("Leash", "Pet Hologram", "Spawn X Pet").</summary>
    public const ushort PetItemSubtype = 89;

    private static readonly Lazy<IReadOnlyList<PetEntry>> _all = new(Build);
    private static readonly ConcurrentDictionary<string, MethodInfo?> _defGetters = new();

    /// <summary>All pets, by name.</summary>
    public static IReadOnlyList<PetEntry> All => _all.Value;

    /// <summary>
    ///     Finds a pet by its list number (1-based, as <c>/pets</c> prints it), item, ability or monster id, or by
    ///     part of its name.
    /// </summary>
    /// <param name="key">The number, id or name.</param>
    /// <returns>The matching pets; several when a name matches more than one.</returns>
    public static IReadOnlyList<PetEntry> Find(string key)
    {
        var all = All;
        if (uint.TryParse(key, out var number))
        {
            if (number >= 1 && number <= all.Count)
            {
                return [all[(int)number - 1]];
            }

            var byId = number == 0 ? [] : all.Where(p => p.ItemId == number || p.AbilityId == number || p.MonsterId == number).ToList();
            if (byId.Count > 0)
            {
                return byId;
            }
        }

        var exact = all.Where(p => p.Name.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
        return exact.Count > 0 ? exact : all.Where(p => p.Name.Contains(key, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private static IReadOnlyList<PetEntry> Build()
    {
        var entries = new List<PetEntry>();
        var reached = new HashSet<uint>();
        var spawns = CustomDBInterface.GetAllNPCSpawnCommandDefs().ToDictionary(def => def.Id);

        var items = SDBInterface.GetAllRootItems()
                                .Where(item => item.Type == (byte)ItemType.Consumable && item.ItemSubtype == PetItemSubtype)
                                .OrderBy(item => item.SdbId);
        foreach (var item in items)
        {
            var abilityId = SDBInterface.GetAbilityModule(item.SdbId)?.AbilityChainId ?? 0;
            if (abilityId == 0)
            {
                continue;
            }

            var found = false;
            var spawnIds = new ChainWalker().SpawnsOfAbility(abilityId);
            foreach (var spawnId in spawnIds)
            {
                if (spawns.TryGetValue(spawnId, out var spawn) && spawn.MonsterId != 0 && PetService.IsPetMonster(spawn.MonsterId))
                {
                    found = true;
                    reached.Add(spawnId);
                    entries.Add(new PetEntry(NameOf(spawn.Comment, spawn.MonsterId), item.SdbId, abilityId, spawn.MonsterId, spawnId));
                }
            }

            if (!found)
            {
                // A pet item whose spawn the custom data doesn't fill in yet (no monster_id): listed, not summonable.
                var empty = spawnIds.FirstOrDefault(id => spawns.GetValueOrDefault(id) is null or { MonsterId: 0 });
                var comment = spawns.GetValueOrDefault(empty)?.Comment;
                var name = string.IsNullOrWhiteSpace(comment) ? $"Item {item.SdbId}" : NameOf(comment, 0);
                entries.Add(new PetEntry(name, item.SdbId, abilityId, 0, empty));
            }
        }

        // Pet spawns no item leads to: summonable only through their ability, when the comment names it.
        foreach (var spawn in spawns.Values.Where(s => s.SetOwner && s.MonsterId != 0 && !reached.Contains(s.Id)))
        {
            if (PetService.IsPetMonster(spawn.MonsterId))
            {
                entries.Add(new PetEntry(NameOf(spawn.Comment, spawn.MonsterId), 0, AbilityOf(spawn.Comment), spawn.MonsterId, spawn.Id));
            }
        }

        // One entry per item and monster (a pet's chain may spawn it from more than one row).
        return entries.GroupBy(e => (e.ItemId, e.MonsterId, e.ItemId == 0 ? e.AbilityId : 0))
                      .Select(g => g.First())
                      .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                      .ThenBy(e => e.ItemId)
                      .ToList();
    }

    // Comments read "<ability id>. <ability name>[ ; note][ (effect n)]".
    private static string NameOf(string? comment, uint monsterId)
    {
        var text = comment ?? string.Empty;
        var dot = text.IndexOf(". ", StringComparison.Ordinal);
        if (dot > 0 && uint.TryParse(text.AsSpan(0, dot), out _))
        {
            text = text[(dot + 2)..];
        }

        foreach (var cut in new[] { " ; ", " (effect " })
        {
            var at = text.IndexOf(cut, StringComparison.Ordinal);
            if (at >= 0)
            {
                text = text[..at];
            }
        }

        text = text.Trim();
        return text.Length > 0 ? text : $"Monster {monsterId}";
    }

    private static uint AbilityOf(string? comment)
    {
        var text = comment ?? string.Empty;
        var dot = text.IndexOf('.');
        return dot > 0 && uint.TryParse(text.AsSpan(0, dot), out var id) && SDBInterface.GetAbilityData(id) != null ? id : 0;
    }

    private static MethodInfo? DefGetter(string commandType)
    {
        return _defGetters.GetOrAdd(commandType, static type =>
        {
            var name = $"Get{type}CommandDef";
            Type[] args = [typeof(uint)];
            return typeof(SDBInterface).GetMethod(name, BindingFlags.Public | BindingFlags.Static, args)
                   ?? typeof(CustomDBInterface).GetMethod(name, BindingFlags.Public | BindingFlags.Static, args);
        });
    }

    /// <summary>Follows an ability's chains, the chains its commands name and the effects they apply, collecting NPCSpawn ids.</summary>
    private sealed class ChainWalker
    {
        private readonly HashSet<uint> _chains = [];
        private readonly HashSet<uint> _effects = [];
        private readonly HashSet<uint> _abilities = [];
        private readonly List<uint> _spawns = [];

        public List<uint> SpawnsOfAbility(uint abilityId)
        {
            Ability(abilityId);
            return _spawns;
        }

        private void Ability(uint abilityId)
        {
            if (abilityId != 0 && _abilities.Add(abilityId) && SDBInterface.GetAbilityData(abilityId) is { } data)
            {
                Chain(data.Chain);
            }
        }

        private void Effect(uint effectId)
        {
            if (effectId == 0 || !_effects.Add(effectId) || SDBInterface.GetStatusEffectData(effectId) is not { } data)
            {
                return;
            }

            Chain(data.ApplyChain);
            Chain(data.UpdateChain);
            Chain(data.DurationChain);
            Chain(data.RemoveChain);
        }

        private void Chain(uint chainId)
        {
            for (var next = chainId; next != 0 && _chains.Add(next);)
            {
                if (SDBInterface.GetBaseCommandDef(next) is not { } command)
                {
                    return;
                }

                Command(command.Id, command.Subtype);
                next = command.Next;
            }
        }

        private void Command(uint commandId, uint subtype)
        {
            if (SDBInterface.GetCommandType(subtype) is not { } typeRecord)
            {
                return;
            }

            var type = (CommandType)typeRecord.Id;
            if (type == CommandType.NPCSpawn)
            {
                _spawns.Add(commandId);
                return;
            }

            if (DefGetter(type.ToString())?.Invoke(null, [commandId]) is not { } def)
            {
                return;
            }

            // Generic: any uint field naming a chain, an effect (of the effect commands) or an ability.
            var isEffectCommand = type is CommandType.ImpactApplyEffect or CommandType.ImpactToggleEffect;
            foreach (var property in def.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.PropertyType != typeof(uint) || property.Name == "Id" || property.GetValue(def) is not uint value || value == 0)
                {
                    continue;
                }

                if (property.Name.EndsWith("Chain", StringComparison.Ordinal))
                {
                    Chain(value);
                }
                else if (isEffectCommand && property.Name == "EffectId")
                {
                    Effect(value);
                }
                else if (property.Name == "AbilityId")
                {
                    Ability(value);
                }
            }
        }
    }
}
