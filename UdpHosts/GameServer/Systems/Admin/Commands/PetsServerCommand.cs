#nullable enable
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using GameServer.Entities.Character;
using GameServer.StaticDB;
using GameServer.Systems.Ai;
using GameServer.Systems.Ai.Behavior;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand(
    "List the pets and how to summon them, summon one, or show the live pets",
    "pets [list [<filter>] | debug [<filter>] | info <pet> | summon <pet> | emote <emote> | active]  (<pet> = list number, item/ability/monster id or name; <emote> = emote id or name; debug lists the ids)",
    "pets",
    "pet",
    "listpets",
    "list_pets")]
public class PetsServerCommand : ServerCommand
{
    private const string _howTo =
        "Summon: /pets summon <pet> (again to dismiss), or /createitem <item> and use it from Consumables (its item id is in /pets info <pet>).";

    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var sub = parameters.Length > 0 ? parameters[0].ToLowerInvariant() : "list";
        var rest = string.Join(' ', parameters.Skip(1));
        switch (sub)
        {
            case "list":
                List(rest, false, context);
                break;
            case "debug":
                List(rest, true, context);
                break;
            case "info":
                Info(rest, context);
                break;
            case "summon":
            case "spawn":
                Summon(rest, context);
                break;
            case "emote":
            case "emotes":
                Emote(rest, context);
                break;
            case "active":
            case "live":
                Active(context);
                break;
            default:
                // "/pets merch" lists what matches.
                List(string.Join(' ', parameters), false, context);
                break;
        }
    }

    private static string Describe(int number, PetEntry pet, bool debug = false)
    {
        if (!debug)
        {
            return pet.CanSpawn ? $"{number}. {pet.Name}" : $"{number}. {pet.Name} (not summonable yet)";
        }

        var item = pet.ItemId != 0 ? $"item {pet.ItemId}" : "no item";
        var ability = pet.AbilityId != 0 ? $"ability {pet.AbilityId}" : "no ability";
        var monster = pet.CanSpawn
            ? $"monster {pet.MonsterId}"
            : pet.NpcSpawnId != 0 ? $"NOT SUMMONABLE, NPCSpawn {pet.NpcSpawnId} has no monster_id" : "NOT SUMMONABLE, its chain reaches no NPCSpawn";
        return $"{number}. {pet.Name}: {item}, {ability}, {monster}";
    }

    private static int NumberOf(PetEntry pet) => PetCatalog.All.ToList().IndexOf(pet) + 1;

    private void List(string filter, bool debug, ServerCommandContext context)
    {
        var all = PetCatalog.All;
        var shown = string.IsNullOrWhiteSpace(filter) ? all : PetCatalog.Find(filter.Trim());
        if (shown.Count == 0)
        {
            SourceFeedback($"No pet matches \"{filter}\"", context);
            return;
        }

        var text = new StringBuilder();
        var blocked = shown.Count(p => !p.CanSpawn);
        var header = string.IsNullOrWhiteSpace(filter) ? $"{all.Count} pets" : $"{shown.Count} of {all.Count} pets match \"{filter}\"";
        text.AppendLine(blocked > 0 ? $"{header} ({blocked} not summonable yet):" : $"{header}:");
        foreach (var pet in shown)
        {
            text.AppendLine(Describe(NumberOf(pet), pet, debug));
        }

        text.AppendLine(_howTo);
        text.Append(debug ? "Details: /pets info <pet>. Live pets: /pets active." : "Details: /pets info <pet>. All ids: /pets debug. Live pets: /pets active.");

        var message = text.ToString();
        Logger.Information("{Message}", message);
        if (context.SourcePlayer == null)
        {
            return;
        }

        if (shown.Count <= 8)
        {
            context.SourcePlayer.SendDebugChat(message);
        }
        else
        {
            context.SourcePlayer.SendDebugLog(message);
            context.SourcePlayer.SendDebugChat($"{shown.Count} pets printed to the console. {_howTo}");
        }
    }

    private PetEntry? Resolve(string key, ServerCommandContext context)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            SourceFeedback("Name a pet: its /pets number, item, ability or monster id, or name", context);
            return null;
        }

        var found = PetCatalog.Find(key.Trim());
        switch (found.Count)
        {
            case 0:
                SourceFeedback($"No pet matches \"{key}\"", context);
                return null;
            case 1:
                return found[0];
            default:
                SourceFeedback(
                    $"{found.Count} pets match \"{key}\": " + string.Join("; ", found.Take(8).Select(p => Describe(NumberOf(p), p))) + (found.Count > 8 ? "; ..." : string.Empty),
                    context);
                return null;
        }
    }

    private void Info(string key, ServerCommandContext context)
    {
        if (Resolve(key, context) is not { } pet)
        {
            return;
        }

        if (!pet.CanSpawn)
        {
            SourceFeedback(
                Describe(NumberOf(pet), pet, debug: true)
                + $". Its item runs ability {pet.AbilityId}; fill in monster_id"
                + (pet.NpcSpawnId != 0 ? $" of NPCSpawn {pet.NpcSpawnId} in aptgss_agsNPCSpawnCommandDef.json" : " once the spawn is found")
                + " to make it summonable.",
                context);
            return;
        }

        var monster = SDBInterface.GetMonster(pet.MonsterId);
        var behavior = monster != null ? BehaviorInstanceMap.Resolve(monster.Behavior, monster.BehaviorInstanceId).Name : "?";
        var animations = context.Shard.AI.Pets.Animations;
        var emotes = animations.EmotesOf(pet.MonsterId);
        var speeds = animations.SpeedsOf(pet.MonsterId);

        var text = new StringBuilder();
        text.AppendLine(Describe(NumberOf(pet), pet, debug: true));
        text.AppendLine($"Spawned by NPCSpawn {pet.NpcSpawnId}; behavior {behavior} (instance {monster?.BehaviorInstanceId ?? 0})");
        text.AppendLine(speeds is { } s
            ? string.Create(CultureInfo.InvariantCulture, $"Anim speeds: walk {s.Walk:0.0}, run {s.Run:0.0}, sprint {s.Sprint:0.0} m/s")
            : "Anim speeds: none in its anim data (fallback used)");
        text.AppendLine(emotes.Count > 0 ? $"Emotes it answers: {string.Join(", ", emotes.Order())}" : "Emotes it answers: none");
        if (pet.MonsterId == MerchMood.MerchMonsterId)
        {
            text.AppendLine(MerchMood.Rules);
            if (context.SourcePlayer?.Inventory is { } inventory)
            {
                var crystite = inventory.GetResourceQuantity(CharacterEntity.CrystiteSdbId);
                text.AppendLine($"With your {crystite} crystite it is {MerchMood.Describe(MerchMood.StateFor(crystite))}. Change it with /crystite <amount>.");
            }
        }

        text.Append(pet.ItemId != 0
            ? $"Summon: /pets summon {NumberOf(pet)}, or /createitem {pet.ItemId} and use it"
            : pet.AbilityId != 0
                ? $"Summon: /pets summon {NumberOf(pet)} (no item reaches it, runs ability {pet.AbilityId})"
                : "Summon: not possible, no item or ability is known for it");
        SourceFeedback(text.ToString(), context);
    }

    private void Summon(string key, ServerCommandContext context)
    {
        var character = context.SourcePlayer?.CharacterEntity;
        if (character == null)
        {
            SourceFeedback("Need a player character to summon a pet", context);
            return;
        }

        if (Resolve(key, context) is not { } pet)
        {
            return;
        }

        if (pet.AbilityId == 0 || !pet.CanSpawn)
        {
            SourceFeedback($"{Describe(NumberOf(pet), pet)}: cannot be summoned", context);
            return;
        }

        var before = context.Shard.AI.Pets.PetsOf(character.EntityId).Count();
        context.Shard.Abilities.HandleActivateAbility(context.Shard, character, pet.AbilityId);
        var after = context.Shard.AI.Pets.PetsOf(character.EntityId).Count();
        SourceFeedback(
            after > before
                ? $"Summoned {pet.Name} (ability {pet.AbilityId}); /pets summon {NumberOf(pet)} again to dismiss it"
                : $"Ran ability {pet.AbilityId} of {pet.Name}: {(after < before ? "pet dismissed" : "no new pet yet (toggled off, refused, or it spawns later)")}",
            context);
    }

    private void Emote(string key, ServerCommandContext context)
    {
        key = key.Trim();
        if (key.Length == 0)
        {
            SourceFeedback("Name an emote: its id or name (wave, roar, dance...)", context);
            return;
        }

        var emote = uint.TryParse(key, out var emoteId)
            ? SDBInterface.GetEmote(emoteId)
            : SDBInterface.GetAllEmotes().FirstOrDefault(e => string.Equals(e.Name, key, System.StringComparison.OrdinalIgnoreCase));
        if (emote == null || string.IsNullOrEmpty(emote.Name))
        {
            SourceFeedback($"No emote \"{key}\"", context);
            return;
        }

        var animations = context.Shard.AI.Pets.Animations;
        var answering = PetCatalog.All.Where(p => p.CanSpawn && animations.CanPlay(p.MonsterId, emote.Id)).ToList();
        if (answering.Count == 0)
        {
            SourceFeedback($"No pet answers {emote.Name} ({emote.Id}): no pet model has that emote", context);
            return;
        }

        var text = new StringBuilder();
        text.AppendLine($"{answering.Count} pets answer {emote.Name} ({emote.Id}):");
        foreach (var pet in answering)
        {
            var hold = animations.Loops(pet.MonsterId, emote.Id)
                ? "loops while you keep it up"
                : string.Create(CultureInfo.InvariantCulture, $"one-shot, holds {PetEmoteHolds.For(pet.MonsterId, emote.Id) / 1000f:0.0#} s");
            text.AppendLine($"{Describe(NumberOf(pet), pet)} ({hold})");
        }

        text.Append("Pets within ~7 m answer about 1 s after your emote.");
        var message = text.ToString();
        Logger.Information("{Message}", message);
        if (context.SourcePlayer == null)
        {
            return;
        }

        if (answering.Count <= 8)
        {
            context.SourcePlayer.SendDebugChat(message);
        }
        else
        {
            context.SourcePlayer.SendDebugLog(message);
            context.SourcePlayer.SendDebugChat($"{answering.Count} pets answer {emote.Name}, printed to the console");
        }
    }

    private void Active(ServerCommandContext context)
    {
        var pets = context.Shard.AI.Pets.All.ToList();
        if (pets.Count == 0)
        {
            SourceFeedback("No live pets on this shard", context);
            return;
        }

        var text = new StringBuilder();
        text.AppendLine($"{pets.Count} live pets:");
        foreach (var (pet, ownerId) in pets)
        {
            var owner = context.Shard.Entities.TryGetValue(ownerId, out var entity) ? entity : null;
            var distance = owner != null ? string.Create(CultureInfo.InvariantCulture, $", {Vector3.Distance(pet.Position, owner.Position):0.0} m from owner") : string.Empty;
            var name = PetCatalog.All.FirstOrDefault(p => p.MonsterId == pet.StaticInfo.CharacterTypeId)?.Name ?? $"Monster {pet.StaticInfo.CharacterTypeId}";
            var mood = pet.StaticInfo.CharacterTypeId == MerchMood.MerchMonsterId ? MerchMoodNow(pet) : string.Empty;
            text.AppendLine($"{name} ({pet.EntityId}) of {owner?.ToString() ?? ownerId.ToString(CultureInfo.InvariantCulture)}{distance}{mood}");
        }

        SourceFeedback(text.ToString().TrimEnd(), context);
    }

    private static string MerchMoodNow(CharacterEntity merch)
    {
        var state = MerchMood.ShownState(merch);
        if (state == 0)
        {
            return ", mood not set yet";
        }

        var look = MerchMood.LooksEvil(merch) ? "Flesh Reaper look" : "Merch look";
        return $", {MerchMood.MoodName(state)} (state {state}), {look}";
    }
}
