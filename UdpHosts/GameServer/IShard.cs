using System;
using System.Collections.Generic;
using System.Threading;
using GameServer.Entities;
using GameServer.Entities.Outpost;
using GameServer.Navigation;
using GameServer.Physics;
using GameServer.Systems.Admin;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Carryables;
using GameServer.Systems.CharacterCreation;
using GameServer.Systems.CharacterLifecycle;
using GameServer.Systems.Chat;
using GameServer.Systems.Combat;
using GameServer.Systems.Duels;
using GameServer.Systems.Encounters;
using GameServer.Systems.EntityManager;
using GameServer.Systems.Loot;
using GameServer.Systems.MovementRelay;
using GameServer.Systems.PlayerRespawn;
using GameServer.Systems.Population;
using GameServer.Systems.Thumping;
using GameServer.Systems.Progression;
using GameServer.Systems.ProjectileSim;
using GameServer.Systems.SystemEvents;
using GameServer.Systems.Turret;
using GameServer.Systems.WeaponSim;
using Serilog;
using Shared.Content.Spawns;
using Shared.Content.Waves;
using Shared.Content.Zones;
using Shared.Udp;

namespace GameServer;

public interface IShard : IPacketSender
{
    ulong InstanceId { get; }
    IDictionary<uint, INetworkPlayer> Clients { get; }

    ZoneContent Content { get; }

    IReadOnlyDictionary<string, SpawnTable> SpawnTables { get; }

    IReadOnlyDictionary<string, CreaturePool> CreaturePools { get; }

    IReadOnlyDictionary<string, WavePlan> WavePlans { get; }

    IDictionary<ulong, IEntity> Entities { get; }
    IDictionary<ulong, IEncounter> Encounters { get; }
    IDictionary<uint, IDictionary<uint, OutpostEntity>> Outposts { get; }
    PhysicsEngine Physics { get; }
    ShardNavigation Navigation { get; }
    AIEngine AI { get; }
    MovementRelay Movement { get; }
    EntityManager EntityMan { get; }
    EncounterManager EncounterMan { get; }
    PopulationDirector Population { get; }

    /// <summary>The zone's resource veins, laid out the first time they're needed.</summary>
    ResourceAreas ResourceAreas { get; }
    AbilitySystem Abilities { get; }
    ProjectileSim ProjectileSim { get; }
    TurretSystem TurretSim { get; }
    WeaponSim WeaponSim { get; }
    ChatService Chat { get; }
    AdminService Admin { get; }
    DamageSystem Damage { get; }
    CombatSim Combat { get; }
    SuperChargeSystem SuperCharge { get; }
    CarryableService Carryables { get; }
    HostilityResolver Hostility { get; }
    CharacterCreationService CharacterCreation { get; }
    CharacterLifecycleService CharacterLifecycle { get; }
    PlayerRespawnService PlayerRespawn { get; }
    LootService Loot { get; }
    ProgressionService Progression { get; }
    DuelService Duels { get; }
    uint ZoneId { get; }
    ShardMetrics Metrics { get; }
    ILogger Logger { get; }
    GameServerSettings Settings { get; }
    EventBus EventBus { get; }

    int CurrentPlayers => Clients.Count;

    ulong CurrentTimeLong { get; }
    uint CurrentTime => unchecked((uint)CurrentTimeLong);
    ushort CurrentShortTime => unchecked((ushort)CurrentTime);

    ulong GetNextGuid(byte type);
    void Run(CancellationToken ct);
    bool Tick(double deltaTime, ulong currentTime, CancellationToken ct);
    void NetworkTick(double deltaTime, ulong currentTime, CancellationToken ct);
    void Wake();
    void Post(Action action, ulong delayMs = 0);
    bool MigrateOut(INetworkPlayer player);
    bool MigrateIn(INetworkPlayer player);
    bool TransferIn(INetworkPlayer player);
}