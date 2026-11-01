using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Shared.Content.Spawns;
using Shared.Content.Waves;
using Shared.Content.Zones;

namespace Shared.Content;

/// <summary>
///     Checks what the JSON reader can't: unique ids, the id format and how fields relate. References into the SDB are
///     the game server's job, the SDB can't be shipped with the content.
/// </summary>
public static partial class ContentValidator
{
    public static IReadOnlyList<ContentProblem> Validate(ZoneContent zone, IReadOnlyCollection<string> spawnTables, IReadOnlyCollection<string>? creaturePools = null)
    {
        creaturePools ??= [];
        var problems = new List<ContentProblem>();
        Check(zone.ZoneId, ContentKinds.Deployables, zone.Deployables, problems, d => d.Id);
        Check(zone.ZoneId, ContentKinds.Outposts, zone.Outposts, problems, null);
        Check(zone.ZoneId, ContentKinds.Meldings, zone.Meldings, problems, m => m.Id);
        Check(zone.ZoneId, ContentKinds.Encounters, zone.Encounters, problems, e => e.Id);
        Check(zone.ZoneId, ContentKinds.Regions, zone.Regions, problems, r => r.Id);

        foreach (var melding in zone.Meldings.Where(m => m.ControlPoints.Count != m.Offsets.Count))
        {
            problems.Add(new ContentProblem(zone.ZoneId, ContentKinds.Meldings.Name, melding.Key, $"{melding.ControlPoints.Count} control points but {melding.Offsets.Count} offsets"));
        }

        foreach (var deployable in zone.Deployables.Where(d => d.Orientation.LengthSquared() < 1e-6f))
        {
            problems.Add(new ContentProblem(zone.ZoneId, ContentKinds.Deployables.Name, deployable.Key, "orientation is all zero"));
        }

        if (!(zone.Settings.Population.ActivationRadius > 0))
        {
            problems.Add(new ContentProblem(zone.ZoneId, "zone", null, "population.activation_radius has to be more than 0"));
        }

        if (zone.Settings.Creatures is { } zoneCreatures && !creaturePools.Contains(zoneCreatures))
        {
            problems.Add(new ContentProblem(zone.ZoneId, "zone", null, $"creature pool {zoneCreatures} doesn't exist"));
        }

        foreach (var region in zone.Regions)
        {
            void Add(string message) => problems.Add(new ContentProblem(zone.ZoneId, ContentKinds.Regions.Name, region.Key, message));

            if (!spawnTables.Contains(region.Table))
            {
                Add($"spawn table {region.Table} doesn't exist");
            }

            if (region.Creatures is { } creatures && !creaturePools.Contains(creatures))
            {
                Add($"creature pool {creatures} doesn't exist");
            }

            switch (region.Shape)
            {
                case CircleShape circle when !(circle.Radius >= 0):
                    Add("radius has to be 0 or more");
                    break;
                case PolygonShape polygon when polygon.Points.Count < 3:
                    Add($"a polygon needs at least 3 points, it has {polygon.Points.Count}");
                    break;
                case PolygonShape polygon when !(polygon.Area() > 0):
                    Add("the polygon's points lie on a line, nothing is inside");
                    break;
            }

            if (region.ActivationRadius is { } activation && !(activation > 0))
            {
                Add("activation_radius has to be more than 0");
            }

            if (region.Population == 0)
            {
                Add("population is 0, nothing would ever spawn");
            }
        }

        return problems;
    }

    public static IReadOnlyList<ContentProblem> Validate(IReadOnlyList<ContentFile<CreaturePool>> files)
    {
        var kind = ContentKinds.CreaturePools.Name;
        var problems = CheckFiles(kind, files, "centauri");
        foreach (var pool in files.SelectMany(file => file.Entries))
        {
            void Add(string message) => problems.Add(new ContentProblem(null, kind, pool.Key, message));

            if (pool.Roles.Count == 0)
            {
                Add("has no roles");
            }

            foreach (var (role, creatures) in pool.Roles)
            {
                if (!IdFormat().IsMatch(role))
                {
                    Add($"role {role}: roles are lowercase letters and digits with dashes, e.g. basic");
                }

                if (creatures.Count == 0)
                {
                    Add($"role {role} has no creatures, leave the role out instead");
                }

                foreach (var creature in creatures)
                {
                    CheckRange(creature.Count, $"count of monster {creature.Monster} in role {role}", Add);
                    if (creature.Weight == 0)
                    {
                        Add($"monster {creature.Monster} in role {role} has weight 0, it would never come");
                    }
                }
            }

            if (pool.Distance is { } distance)
            {
                CheckRange(distance, "distance", Add);
            }
        }

        return problems;
    }

    /// <param name="roles">Every role of the creature pools, a role no pool has is a typo.</param>
    public static IReadOnlyList<ContentProblem> Validate(IReadOnlyList<ContentFile<WavePlan>> files, IReadOnlyCollection<string> roles)
    {
        var kind = ContentKinds.WavePlans.Name;
        var problems = CheckFiles(kind, files, "thumper");
        foreach (var plan in files.SelectMany(file => file.Entries))
        {
            void Add(string message) => problems.Add(new ContentProblem(null, kind, plan.Key, message));

            if (!(plan.IntervalSeconds > 0))
            {
                Add("interval_seconds has to be more than 0");
            }

            if (!(plan.IntervalJitterSeconds >= 0 && plan.IntervalJitterSeconds < plan.IntervalSeconds))
            {
                Add("interval_jitter_seconds has to be at least 0 and less than interval_seconds");
            }

            CheckRange(plan.Distance, "distance", Add);
            if (plan.Stages.Count == 0)
            {
                Add("has no stages, nothing would ever spawn");
            }

            for (var i = 0; i < plan.Stages.Count; i++)
            {
                var stage = plan.Stages[i];
                if (stage.Every == 0)
                {
                    Add($"every of stage {i + 1} is 0, use 1 for every group");
                }

                if (stage.Groups.Count == 0)
                {
                    Add($"stage {i + 1} has no groups");
                }

                foreach (var group in stage.Groups)
                {
                    CheckRoles(group.Roles, $"a group of stage {i + 1}", roles, Add);
                    if (group.Weight == 0)
                    {
                        Add($"a group of stage {i + 1} has weight 0, it would never come");
                    }
                }
            }

            if (plan.Boss is { } boss)
            {
                CheckRoles(boss.Roles, "the boss", roles, Add);
                if (boss.AtSeconds.Max < boss.AtSeconds.Min)
                {
                    Add("boss.at_seconds ends before it starts");
                }
            }
        }

        return problems;
    }

    public static IReadOnlyList<ContentProblem> Validate(IReadOnlyList<SpawnTableFile> files)
    {
        var kind = ContentKinds.SpawnTables.Name;
        var problems = new List<ContentProblem>();

        // Ids are unique across all files, regions refer to tables without naming the file
        var tables = files.SelectMany(file => file.Tables.Select(table => (file.Family, Table: table))).ToList();
        foreach (var duplicate in tables.GroupBy(t => t.Table.Id).Where(g => g.Count() > 1))
        {
            problems.Add(new ContentProblem(null, kind, duplicate.Key, $"id used {duplicate.Count()} times, in {string.Join(", ", duplicate.Select(t => $"{t.Family}.json"))}"));
        }

        foreach (var command in tables.SelectMany(t => (t.Table.ActivatedBy ?? []).Select(id => (Id: id, t.Table))).GroupBy(c => c.Id).Where(g => g.Count() > 1))
        {
            problems.Add(new ContentProblem(null, kind, null, $"command {command.Key} activates {string.Join(" and ", command.Select(c => c.Table.Id))}, it can only spawn one table"));
        }

        foreach (var (_, table) in tables)
        {
            void Add(string message) => problems.Add(new ContentProblem(null, kind, table.Key, message));

            if (!IdFormat().IsMatch(table.Id))
            {
                Add("ids are lowercase letters and digits with dashes, e.g. brontodon-herd");
            }

            CheckRange(table.RespawnSeconds, "respawn_seconds", Add);
            if (table.Level is { } level)
            {
                CheckRange(level, "level", Add);
                if (level.Min == 0 || level.Max > byte.MaxValue)
                {
                    Add("levels go from 1 to 255");
                }
            }

            if (table.Groups.Count == 0)
            {
                Add("has no groups");
            }

            for (var i = 0; i < table.Groups.Count; i++)
            {
                var group = table.Groups[i];
                if (group.Spread is { } groupSpread && !(groupSpread >= 0))
                {
                    Add($"group {i + 1} has a spread below 0");
                }

                var spread = group.Spread ?? GroupStyleDefaults.Spread(group.Style);
                var leash = group.LeashDistance ?? GroupStyleDefaults.LeashDistance(group.Style);
                if (!(leash > spread))
                {
                    Add($"group {i + 1} has a leash_distance of {leash} m within its spread of {spread} m, its members would give up the chase over and over");
                }

                if (group.AssistDistance is { } assist && !(assist >= 0))
                {
                    Add($"group {i + 1} has an assist_distance below 0");
                }

                if (group.Weight == 0)
                {
                    Add($"group {i + 1} has weight 0, it would never spawn");
                }

                if (group.Members.Sum(m => (long)m.Count.Min) == 0)
                {
                    Add($"group {i + 1} can turn out empty, at least one member needs a count of 1 or more");
                }

                foreach (var member in group.Members)
                {
                    CheckRange(member.Count, $"count of monster {member.Monster} in group {i + 1}", Add);
                }
            }
        }

        return problems;
    }

    private static void CheckRoles(IReadOnlyList<string> groupRoles, string name, IReadOnlyCollection<string> roles, System.Action<string> add)
    {
        if (groupRoles.Count == 0)
        {
            add($"{name} has no roles");
        }

        foreach (var role in groupRoles.Distinct().Where(role => !roles.Contains(role)))
        {
            add($"{name} needs role {role}, no creature pool has it");
        }
    }

    // Ids are unique across all files, regions and encounters refer to them without naming the file
    private static List<ContentProblem> CheckFiles<T>(string kind, IReadOnlyList<ContentFile<T>> files, string example)
        where T : ContentEntry
    {
        var problems = new List<ContentProblem>();
        var entries = files.SelectMany(file => file.Entries.Select(entry => (file.Family, Entry: entry))).ToList();
        foreach (var duplicate in entries.GroupBy(e => e.Entry.Key).Where(g => g.Count() > 1))
        {
            problems.Add(new ContentProblem(null, kind, duplicate.Key, $"id used {duplicate.Count()} times, in {string.Join(", ", duplicate.Select(e => $"{e.Family}.json"))}"));
        }

        foreach (var (_, entry) in entries.Where(e => !IdFormat().IsMatch(e.Entry.Key)))
        {
            problems.Add(new ContentProblem(null, kind, entry.Key, $"ids are lowercase letters and digits with dashes, e.g. {example}"));
        }

        return problems;
    }

    private static void CheckRange(NumberRange range, string name, System.Action<string> add)
    {
        if (range.Min > range.Max)
        {
            add($"{name} goes from {range.Min} down to {range.Max}, the smaller number comes first");
        }
    }

    private static void Check<T>(uint zoneId, ContentKind<T> kind, IReadOnlyList<T> entries, List<ContentProblem> problems, System.Func<T, string>? id)
        where T : ContentEntry
    {
        foreach (var duplicate in entries.GroupBy(e => e.Key).Where(g => g.Count() > 1))
        {
            problems.Add(new ContentProblem(zoneId, kind.Name, duplicate.Key, $"id used {duplicate.Count()} times"));
        }

        if (id == null)
        {
            return;
        }

        foreach (var entry in entries.Where(e => !IdFormat().IsMatch(id(e))))
        {
            problems.Add(new ContentProblem(zoneId, kind.Name, entry.Key, "ids are lowercase letters and digits with dashes, e.g. ne-brontodon-01"));
        }
    }

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex IdFormat();
}
