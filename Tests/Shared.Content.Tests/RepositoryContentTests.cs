using System;
using System.IO;
using System.Linq;

namespace Shared.Content.Tests;

/// <summary>The content in this repository has to load and validate, CI catches a broken edit before the server does.</summary>
[TestClass]
public sealed class RepositoryContentTests
{
    [TestMethod]
    public void TheSpawnTables_LoadWithoutProblems()
    {
        var problems = ContentValidator.Validate(ContentFolder.LoadSpawnTables(ContentRoot()));

        Assert.IsEmpty(problems, string.Join("\n", problems));
    }

    [TestMethod]
    public void TheCreaturePoolsAndWavePlans_LoadWithoutProblems()
    {
        var root = ContentRoot();
        var pools = ContentFolder.LoadFiles(root, ContentKinds.CreaturePools);
        var roles = pools.SelectMany(file => file.Entries).SelectMany(pool => pool.Roles.Keys).ToHashSet();

        var problems = ContentValidator.Validate(pools).Concat(ContentValidator.Validate(ContentFolder.LoadFiles(root, ContentKinds.WavePlans), roles)).ToList();

        Assert.IsEmpty(problems, string.Join("\n", problems));
    }

    [TestMethod]
    public void EveryZone_LoadsWithoutProblems()
    {
        var root = ContentRoot();
        var spawnTables = ContentFolder.LoadSpawnTables(root).SelectMany(file => file.Tables).Select(table => table.Id).ToHashSet();
        var pools = ContentFolder.LoadFiles(root, ContentKinds.CreaturePools).SelectMany(file => file.Entries).Select(pool => pool.Id).ToHashSet();

        foreach (var zoneId in ContentFolder.Zones(root))
        {
            var problems = ContentValidator.Validate(ContentFolder.LoadZone(root, zoneId), spawnTables, pools);

            Assert.IsEmpty(problems, string.Join("\n", problems));
        }
    }

    private static string ContentRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "PIN.sln")))
            {
                return Path.Combine(folder.FullName, "UdpHosts", "GameServer", "Content");
            }
        }

        throw new InvalidOperationException("Can't find PIN.sln above " + AppContext.BaseDirectory);
    }
}
