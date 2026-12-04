using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AeroMessages.GSS.Character;
using AeroMessages.GSS.Character.Event;
using GameServer.Data;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.StaticDB.Records.dbelitelevels;
using GameServer.Systems.Progression;

namespace GameServer.Systems.Admin.Commands;

[ServerCommand("Set the elite rank, xp, points and upgrade levels of your current battleframe", "elite list [all] | elite rank <rank> [xp] | elite xp <amount> | elite points <points> | elite set <upgrade id|name> <level> | elite clear", "elite")]
public class EliteServerCommand : ProgressionServerCommand
{
    private const string Usage = "Usage: elite list [all] | elite rank <rank> [xp] | elite xp <amount> | elite points <points> | elite set <upgrade id|name> <level> | elite clear";

    public override void Execute(string[] parameters, ServerCommandContext context)
    {
        var (success, player) = ResolveSourcePlayer(context);
        if (!success)
        {
            return;
        }

        var character = player.CharacterEntity;
        var progression = player.Battleframes?.Get(character.CurrentLoadout?.ChassisID ?? 0);
        if (progression == null)
        {
            SourceFeedback("No progression for the current battleframe", context);
            return;
        }

        switch (parameters.FirstOrDefault()?.ToLowerInvariant())
        {
            case "list":
                if (parameters.Length > 1 && parameters[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    ListAll(context);
                }
                else
                {
                    List(player, progression, context);
                }

                return;
            case "rank":
                if (parameters.Length < 2 || !uint.TryParse(parameters[1], out var rank) || (parameters.Length > 2 && !ulong.TryParse(parameters[2], out _)))
                {
                    SourceFeedback("Usage: elite rank <rank> [xp]", context);
                    return;
                }

                context.Shard.Progression.Elite.SetRank(player, progression.ChassisId, rank, parameters.Length > 2 ? ulong.Parse(parameters[2]) : 0);
                List(player, progression, context);
                return;
            case "xp":
                if (parameters.Length != 2 || !ulong.TryParse(parameters[1], out var xp))
                {
                    SourceFeedback("Usage: elite xp <amount>", context);
                    return;
                }

                context.Shard.Progression.Elite.AddXp(player, progression.ChassisId, xp);
                List(player, progression, context);
                return;
            case "points":
                if (parameters.Length != 2 || !uint.TryParse(parameters[1], out var points))
                {
                    SourceFeedback("Usage: elite points <points>", context);
                    return;
                }

                context.Shard.Progression.Elite.SetPoints(player, progression.ChassisId, points);
                List(player, progression, context);
                return;
            case "set":
                if (!Set(parameters, progression, context))
                {
                    return;
                }

                player.Battleframes.PersistUpgrades(progression.ChassisId);
                break;
            case "clear":
                progression.PreviousUpgrades.Clear();
                player.Battleframes.PersistUpgrades(progression.ChassisId);
                SourceFeedback("Cleared all elite upgrades", context);
                break;
            default:
                SourceFeedback(Usage, context);
                return;
        }

        character.ApplyLoadout(character.CurrentLoadout);
        context.Shard.Progression.Elite.SendUpgradesChanged(player, progression, true);
        List(player, progression, context);
    }

    private static EliteLevelsUpgradeTable FindUpgrade(string query)
    {
        if (uint.TryParse(query, out var id))
        {
            return SDBInterface.GetEliteLevelsUpgrade(id);
        }

        var normalized = Normalize(query);
        return SDBInterface.GetEliteLevelsUpgrades().FirstOrDefault(upgrade => Normalize(upgrade.Name) == normalized);
    }

    private static string Normalize(string value) => new string((value ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static string FormatTarget(EliteLevelsUpgradeTable upgrade)
    {
        if (upgrade.AttributeCategory != 0)
        {
            return $"category {upgrade.AttributeCategory}";
        }

        return upgrade.ItemAttribute != 0 ? $"attribute {upgrade.ItemAttribute}" : "no stat";
    }

    private bool Set(string[] parameters, BattleframeProgression progression, ServerCommandContext context)
    {
        if (parameters.Length < 3 || !uint.TryParse(parameters[^1], out var level))
        {
            SourceFeedback("Usage: elite set <upgrade id|name> <level>", context);
            return false;
        }

        var query = string.Join(' ', parameters[1..^1]);
        var upgrade = FindUpgrade(query);
        if (upgrade == null)
        {
            SourceFeedback($"Unknown elite upgrade: {query}, see elite list all", context);
            return false;
        }

        var maxLevel = EliteBonuses.GetMaxLevel(upgrade);
        if (level > maxLevel)
        {
            SourceFeedback($"{upgrade.Name} goes up to level {maxLevel}", context);
            return false;
        }

        progression.PreviousUpgrades.RemoveAll(taken => taken.UpgradeId == upgrade.Id);
        if (level > 0)
        {
            progression.PreviousUpgrades.Add(new BattleframeUpgrade(upgrade.Id, level));
        }

        SourceFeedback($"Set {upgrade.Name} ({upgrade.Id}) to level {level}", context);
        return true;
    }

    private void List(INetworkPlayer player, BattleframeProgression progression, ServerCommandContext context)
    {
        var upgrades = progression.PreviousUpgrades
            .Select(taken => (taken, upgrade: SDBInterface.GetEliteLevelsUpgrade(taken.UpgradeId)))
            .Select(pair => pair.upgrade == null
                ? $"{pair.taken.UpgradeId} x{pair.taken.Count}"
                : $"{pair.upgrade.Name} ({pair.upgrade.Id}) level {pair.taken.Count}: {EliteBonuses.GetUpgradeBonus(pair.upgrade, pair.taken.Count).ToString("0.###", CultureInfo.InvariantCulture)} to {FormatTarget(pair.upgrade)}");
        var lines = upgrades.ToList();
        var header = $"Elite rank {progression.EliteLevel}, {progression.CurrentEliteXp}/{EliteService.GetRankCost(progression.EliteLevel)} xp, {progression.ElitePoints} points, {progression.AvailableUpgrades.Count} awards on offer";
        SourceFeedback(lines.Count == 0 ? $"{header}\nNo elite upgrades" : $"{header}\n{string.Join('\n', lines)}", context);
    }

    private void ListAll(ServerCommandContext context)
    {
        var lines = SDBInterface.GetEliteLevelsUpgrades()
            .OrderBy(upgrade => upgrade.Id)
            .Select(upgrade =>
            {
                var maxLevel = EliteBonuses.GetMaxLevel(upgrade);
                return $"{upgrade.Id} {upgrade.Name}: {FormatTarget(upgrade)}, max level {(maxLevel == uint.MaxValue ? "unlimited" : maxLevel)}";
            });
        SourceFeedback(string.Join('\n', lines), context);
    }
}
