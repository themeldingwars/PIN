using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using DemoRenderer;
using GameServer.Entities;
using GameServer.Entities.Outpost;
using GameServer.Navigation;
using GameServer.Physics;
using GameServer.Protocol;
using GameServer.Systems.Admin;
using GameServer.Systems.Aptitude;
using GameServer.Systems.Carryables;
using GameServer.Systems.CharacterCreation;
using GameServer.Systems.CharacterLifecycle;
using GameServer.Systems.Chat;
using GameServer.Systems.Combat;
using GameServer.Systems.Content;
using GameServer.Systems.Duels;
using GameServer.Systems.Encounters;
using GameServer.Systems.EntityManager;
using GameServer.Systems.Loot;
using GameServer.Systems.MovementRelay;
using GameServer.Systems.NpcDeath;
using GameServer.Systems.PlayerRespawn;
using GameServer.Systems.Population;
using GameServer.Systems.Thumping;
using GameServer.Systems.Progression;
using GameServer.Systems.ProjectileSim;
using GameServer.Systems.SystemEvents;
using GameServer.Systems.Turret;
using GameServer.Systems.WeaponSim;
using GameServer.Systems.ZoneBorders;
using Shared.Common;
using Shared.Content.Spawns;
using Shared.Content.Waves;
using Shared.Content.Zones;
using Shared.Udp;

namespace GameServer;

public class Shard : IShard
{
    private const ulong _pingTimeIntervalMs = 500;
    private readonly AutoResetEvent _wake = new(false);
    private readonly TimeSpan _gameTickRate;
    private readonly ContentStore _content;
    private ResourceAreas _resourceAreas;
    private readonly ConcurrentQueue<(ulong DueTime, Action Action)> _postedActions = new();
    private readonly List<(ulong DueTime, Action Action)> _waitingActions = new();

    private long _startTime;
    private ulong _lastPingTime;
    private TimeSpan _lastNetTick;
    private Thread _debugRendererThread;

    public Shard(TimeSpan gameTickRate, ulong instanceId, uint zoneId, GameServerSettings settings, ContentStore content, IPacketSender sender, Serilog.ILogger logger)
    {
        _gameTickRate = gameTickRate;
        _content = content;
        InstanceId = instanceId;
        Settings = settings;
        ZoneId = zoneId;
        Sender = sender;
        Logger = logger;
        Clients = new ConcurrentDictionary<uint, INetworkPlayer>();
        Entities = new ConcurrentDictionary<ulong, IEntity>();
        Metrics = new ShardMetrics(zoneId, () => Clients.Count, () => Entities.Count);
        Encounters = new ConcurrentDictionary<ulong, IEncounter>();
        Outposts = new ConcurrentDictionary<uint, IDictionary<uint, OutpostEntity>>();
        EventBus = new EventBus();
        Movement = new MovementRelay(this);
        var debugCallbacks = new DebugProjectileHitCallbacks(this);
        Physics = new PhysicsEngine(
            new()
            {
                ZoneId = zoneId,
                MapsPath = Settings.MapsPath,
                AssetDBPath = Settings.AssetDBPath,
                LoadMapsCollision = Settings.LoadMapsCollision,
                IsDebugPipeClient = false,
                EnableDebugPipe = false,
                CachePath = Settings.CachePath,
                ForceReload = Settings.ForceReloadZone,
                SplitNewEden = Settings.SplitNewEden,
                ShareChunks = Settings.ShareChunkCollision,
                EnablePhysicsDebugRenderer = Settings.EnablePhysicsDebugRenderer,
                PhysicsDebugRendererFrameRate = Settings.PhysicsDebugRendererFrameRate,
                PhysicsDebugRendererShowConstraints = false,
                PhysicsDebugRendererShowContacts = false,
                PhysicsDebugRendererShowBoundingBoxes = false
            },
            EventBus,
            Movement,
            debugCallbacks);
        Navigation = new ShardNavigation(zoneId, Settings, logger);
        Hostility = new HostilityResolver();
        AI = new AIEngine(this);
        Abilities = new AbilitySystem(this);
        EntityMan = new EntityManager(this);
        EncounterMan = new EncounterManager(this);
        Population = new PopulationDirector(this);
        WeaponSim = new WeaponSim(this);
        TurretSim = new TurretSystem(this);
        ProjectileSim = new ProjectileSim(this, debugCallbacks);
        Chat = new ChatService(this, EventBus);
        Admin = new AdminService(this);
        var npcDeathRules = new StandardNpcDeathRules();
        Damage = new DamageSystem(EventBus, this, npcDeathRules);
        SuperCharge = new SuperChargeSystem(this);
        Carryables = new CarryableService(this, EventBus);
        Combat = new CombatSim(EventBus, EntityMan, Damage, this);
        CharacterLifecycle = new CharacterLifecycleService(this, EventBus, new StandardCharacterLifecycleRules());
        PlayerRespawn = new PlayerRespawnService(this, EventBus, new StandardPlayerRespawnRules(), CharacterLifecycle);
        NpcDeath = new NpcDeathService(this, EventBus, npcDeathRules);
        Loot = new LootService(this, EventBus, new StandardLootRules());
        Progression = new ProgressionService(this, EventBus, new StandardProgressionRules());
        Duels = new DuelService(this, EventBus, new StandardDuelRules());
        CharacterCreation = new CharacterCreationService(this, EventBus, new StandardCharacterCreationRules());
        ZoneBorders = new ZoneBorderService(this);
    }

    public DateTime StartTime => DateTimeExtensions.Epoch.AddSeconds(_startTime);
    public IDictionary<ulong, IEntity> Entities { get; protected set; }
    public IDictionary<ulong, IEncounter> Encounters { get; protected set; }
    public IDictionary<uint, IDictionary<uint, OutpostEntity>> Outposts { get; protected set; }
    public IDictionary<uint, INetworkPlayer> Clients { get; }
    public ZoneContent Content => _content.Zone(ZoneId);
    public IReadOnlyDictionary<string, SpawnTable> SpawnTables => _content.SpawnTables;
    public IReadOnlyDictionary<string, CreaturePool> CreaturePools => _content.CreaturePools;
    public IReadOnlyDictionary<string, WavePlan> WavePlans => _content.WavePlans;
    public EventBus EventBus { get; }
    public PhysicsEngine Physics { get; }
    public ShardNavigation Navigation { get; }
    public AIEngine AI { get; }
    public MovementRelay Movement { get; }
    public EntityManager EntityMan { get; }
    public EncounterManager EncounterMan { get; }
    public PopulationDirector Population { get; }

    public ResourceAreas ResourceAreas => _resourceAreas ??= ResourceAreas.For(ZoneId, Content.Outposts);
    public AbilitySystem Abilities { get; }
    public ProjectileSim ProjectileSim { get; }
    public WeaponSim WeaponSim { get; }
    public TurretSystem TurretSim { get; }
    public ChatService Chat { get; }
    public AdminService Admin { get; }
    public DamageSystem Damage { get; }
    public SuperChargeSystem SuperCharge { get; }
    public CarryableService Carryables { get; }
    public HostilityResolver Hostility { get; }
    public CombatSim Combat { get; }
    public CharacterCreationService CharacterCreation { get; }
    public CharacterLifecycleService CharacterLifecycle { get; }
    public PlayerRespawnService PlayerRespawn { get; }
    public NpcDeathService NpcDeath { get; }
    public LootService Loot { get; }
    public ProgressionService Progression { get; }
    public DuelService Duels { get; }
    public ZoneBorderService ZoneBorders { get; }
    public ulong InstanceId { get; }
    public uint ZoneId { get; }
    public ShardMetrics Metrics { get; }
    public ulong CurrentTimeLong { get; private set; }
    public uint CurrentTime => unchecked((uint)CurrentTimeLong);
    public ushort CurrentShortTime => unchecked((ushort)CurrentTime);
    public Serilog.ILogger Logger { get; }
    public GameServerSettings Settings { get; }
    private IPacketSender Sender { get; }

    public void Run(CancellationToken ct)
    {
        if (Settings.EnablePhysicsDebugRenderer)
        {
            // Build the one-shot navmesh overlay mesh (from the already-loaded DtNavMesh) before the
            // GL window thread starts rendering. Runs here, before the tick loop, so the GL thread
            // never races the extraction; the mesh cache lock serializes the upload with the GL thread.
            Physics.DebugRenderExtractNavMesh(Navigation.Default.Mesh);
            SpawnDebugRenderer(ct);
        }

        Utils.RunThread(RunThread, ct);
    }

    public void NetworkTick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();

        // Handle timeout, reliable retransmission, normal rx/tx
        foreach (var client in Clients.Values)
        {
            try
            {
                client.NetworkTick(deltaTime, currentTime, ct);
            }
            catch (Exception e)
            {
                Logger.Error(e, "Network tick of socket {SocketId} failed", client.SocketId);
                try
                {
                    client.Close("its network tick failed");
                }
                catch (Exception closeError)
                {
                    // Closing saves and leaves the shard, the broken client state can make that throw too
                    Logger.Error(closeError, "Closing socket {SocketId} failed", client.SocketId);
                }
            }
        }

        Metrics.NetworkTick(start);
    }

    /// <summary>
    ///     Send an already serialized GSS message to the players of this shard. The caller serializes the
    ///     message once; each recipient only pays for its own sequence number and channel headers.
    /// </summary>
    /// <param name="entityId">Id of the entity the message is for</param>
    /// <param name="messageId">GSS message id</param>
    /// <param name="typecode">GSS typecode the message rides on</param>
    /// <param name="messageData">Serialized message body</param>
    /// <param name="channelType">GSS channel to send on: ReliableGss or UnreliableGss</param>
    /// <param name="filter">Optional filter deciding which players receive the message</param>
    public void BroadcastGssMessage(ulong entityId, byte messageId, byte typecode, ReadOnlySpan<byte> messageData, ChannelType channelType = ChannelType.UnreliableGss, Predicate<INetworkPlayer> filter = null)
    {
        foreach (var client in Clients.Values)
        {
            if (client.CanReceiveGSS && (filter == null || filter(client)))
            {
                client.NetChannels[channelType].SendGssMessage(entityId, messageId, typecode, messageData);
            }
        }
    }

    /// <summary>
    ///     Send an already serialized Matrix message to the players of this shard
    /// </summary>
    /// <param name="messageId">Wire id of the matrix message</param>
    /// <param name="messageData">Serialized message body</param>
    /// <param name="filter">Optional filter deciding which players receive the message</param>
    public void BroadcastMatrixMessage(byte messageId, ReadOnlySpan<byte> messageData, Predicate<INetworkPlayer> filter = null)
    {
        foreach (var client in Clients.Values)
        {
            if (filter == null || filter(client))
            {
                client.NetChannels[ChannelType.Matrix].SendMatrixMessage(messageId, messageData);
            }
        }
    }

    /// <summary>
    ///     Runs the action on the shard thread at the start of the first tick after the delay. Any thread may call this,
    ///     it's the way for timers and RIN events to touch shard state.
    /// </summary>
    /// <param name="delayMs">How long to wait at least, in milliseconds</param>
    public void Post(Action action, ulong delayMs = 0)
    {
        var dueTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + delayMs;
        _postedActions.Enqueue((dueTime, action));
    }

    public bool Tick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        CurrentTimeLong = currentTime;

        var start = Stopwatch.GetTimestamp();
        RunPostedActions(currentTime);
        var last = Metrics.Tick(ShardSystem.Posted, start);

        // AI runs after physics so it can read the integrated pose back from dynamic NPC bodies,
        // steer, and broadcast the result. Players (kinematic) are unaffected by the ordering.
        Physics.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Physics, last);
        AI.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.AI, last);
        EntityMan.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Entities, last);
        EncounterMan.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Encounters, last);
        Population.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Population, last);
        Abilities.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Abilities, last);
        WeaponSim.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Weapons, last);
        TurretSim.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Turrets, last);
        ProjectileSim.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Projectiles, last);
        Damage.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Damage, last);
        SuperCharge.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.SuperCharge, last);
        Carryables.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Carryables, last);
        CharacterLifecycle.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Lifecycle, last);
        PlayerRespawn.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Respawn, last);
        Loot.Tick(deltaTime, currentTime, ct);
        last = Metrics.Tick(ShardSystem.Loot, last);
        ZoneBorders.Tick(currentTime);
        last = Metrics.Tick(ShardSystem.Borders, last);
        UpdatePingTimes(currentTime);
        EventBus.Flush();
        Metrics.Tick(ShardSystem.Events, last);
        Metrics.Tick(ShardSystem.All, start);

        return true;
    }

    public bool MigrateOut(INetworkPlayer player)
    {
        if (Clients.ContainsKey(player.SocketId))
        {
            EncounterMan.OnPlayerLeft(player);

            if (Entities.ContainsKey(player.CharacterId))
            {
                try
                {
                    EntityMan.Remove(player.CharacterId);
                }
                catch (Exception e)
                {
                    // The login check refuses the character for as long as its entity is here
                    Logger.Error(e, "Removing the character {CharacterId:X} of socket {SocketId} failed", player.CharacterId, player.SocketId);
                    Entities.Remove(player.CharacterId);
                }
            }

            Clients.Remove(player.SocketId);
            player.Views.Clear();
            player.NetChannels[ChannelType.UnreliableGss].DropViews(InstanceId);
            EntityMan.OnPlayerLeft(player);
            Admin.ClearPlayer(player);
            return true;
        }

        return false;
    }

    public bool MigrateIn(INetworkPlayer player)
    {
        if (Clients.ContainsKey(player.SocketId))
        {
            return true;
        }

        player.Init(this);

        Clients.Add(player.SocketId, player);

        return true;
    }

    public bool TransferIn(INetworkPlayer player)
    {
        if (Clients.ContainsKey(player.SocketId))
        {
            return true;
        }

        // Unlike MigrateIn this keeps the client's channels, so it's safe for a connection that's already talking to us
        player.AssignShard(this);

        Clients.Add(player.SocketId, player);

        return true;
    }

    public async Task<bool> SendAsync(Memory<byte> packet, IPEndPoint endPoint)
    {
        return await Sender.SendAsync(packet, endPoint);
    }

    public ulong GetNextGuid(byte type = 0)
    {
        return GuidService.GetNext(this, type);
    }

    public void Wake()
    {
        _wake.Set();
    }

    private void SpawnDebugRenderer(CancellationToken ct)
    {
        var bodyFrames = Physics.DebugBodyFrames;
        var staticFrames = Physics.DebugStaticFrames;
        var meshCache = Physics.DebugRendererMeshCache;
        var cameraState = Physics.DebugCameraState;
        var showFlagsState = Physics.DebugShowFlagsState;
        if (bodyFrames == null || staticFrames == null)
        {
            Logger.Warning("Physics debug renderer requested but the engine did not initialize the frame buffers");
            return;
        }

        Action<CancellationToken> runWindow = token =>
        {
            try
            {
                Func<DemoRenderer.ShapeDrawing.MeshInstance?> navMeshProvider =
                    () => Physics.DebugNavMesh is { Ready: true } nm ? nm.Instance : null;
                using var window = new PhysicsDebugWindow(
                    $"PIN Physics Debug - Zone {ZoneId}",
                    new BepuUtilities.Int2(1280, 720),
                    bodyFrames,
                    staticFrames,
                    Physics.DebugRendererFrameRate,
                    null,
                    meshCache,
                    ResolveDebugPosition,
                    cameraState,
                    showFlagsState,
                    navMeshProvider,
                    false);
                window.Run(token);
            }
            catch (Exception e)
            {
                Logger.Error(e, "Physics debug renderer window failed to run");
            }
        };
        _debugRendererThread = Utils.RunThread(runWindow, ct);
    }

    /// <summary>
    ///     Resolves a world position to a display string for the debug renderer overlay (the zone chunk
    ///     and subchunk the position falls in). Backed by the spatial index the zone loader builds.
    ///     Returns empty when the position is outside the loaded zone.
    /// </summary>
    /// <param name="position">The world position to resolve.</param>
    /// <returns>The chunk/subchunk label for the position, or an empty string when outside the loaded zone.</returns>
    private string ResolveDebugPosition(Vector3 position)
    {
        var index = Physics.DebugZoneSpatialIndex;
        if (index == null || !index.TryResolve(position, out var chunkName, out var subChunkName))
        {
            return string.Empty;
        }

        return $"Chunk: {chunkName}   SubChunk: {subChunkName}";
    }

    private void UpdatePingTimes(ulong currentTime)
    {
        if (currentTime < _lastPingTime + _pingTimeIntervalMs)
        {
            return;
        }

        _lastPingTime = currentTime;
        foreach (var client in Clients.Values)
        {
            client.CharacterEntity?.SetPingTime(CurrentTime);
        }
    }

    private void RunThread(CancellationToken ct)
    {
        _startTime = (long)DateTime.UtcNow.UnixTimestampUtc();
        _lastNetTick = TimeSpan.Zero;

        var stopwatch = Stopwatch.StartNew();
        var lastTick = TimeSpan.Zero;
        var nextTick = TimeSpan.Zero;
        var waitHandles = new[] { _wake, ct.WaitHandle };
        var failedTicks = 0;
        var lastTickFailureLog = TimeSpan.FromSeconds(-1);

        while (!ct.IsCancellationRequested)
        {
            // Packets get handled and acked right away, the live servers answered within a few ms
            NetworkTick(stopwatch.Elapsed, ct);

            var now = stopwatch.Elapsed;
            if (now >= nextTick)
            {
                var currentUnixTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                try
                {
                    if (!Tick((now - lastTick).TotalMilliseconds, currentUnixTimestamp, ct))
                    {
                        break;
                    }
                }
                catch (Exception e)
                {
                    // Skips the rest of this tick, the shard keeps running. The queued events still go out, so the queue
                    // can't grow without end, and a tick that fails every time only logs once a second.
                    EventBus.Flush();
                    failedTicks++;
                    if (now - lastTickFailureLog >= TimeSpan.FromSeconds(1))
                    {
                        Logger.Error(e, "Tick of shard {ShardId:X16} failed, {FailedTicks} times since the last report", InstanceId, failedTicks);
                        lastTickFailureLog = now;
                        failedTicks = 0;
                    }
                }

                lastTick = now;

                nextTick += _gameTickRate;

                // No catch-up burst after a late tick
                if (nextTick < now)
                {
                    nextTick = now;
                }

                // Send what the tick produced now, not after the wait
                NetworkTick(stopwatch.Elapsed, ct);
            }

            // An instance can close itself during its tick, its token's wait handle is disposed then
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var wait = nextTick - stopwatch.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                // Rounded up, a wait below 1 ms would return at once and spin
                WaitHandle.WaitAny(waitHandles, (int)Math.Ceiling(wait.TotalMilliseconds));
            }
        }

        stopwatch.Stop();
    }

    private void RunPostedActions(ulong currentTime)
    {
        while (_postedActions.TryDequeue(out var posted))
        {
            _waitingActions.Add(posted);
        }

        for (var i = 0; i < _waitingActions.Count; i++)
        {
            if (_waitingActions[i].DueTime > currentTime)
            {
                continue;
            }

            var action = _waitingActions[i].Action;
            _waitingActions.RemoveAt(i);
            i--;

            // Nothing above the shard thread catches, so one bad RIN event or timer would end the process
            try
            {
                action();
            }
            catch (Exception e)
            {
                Logger.Error(e, "A posted action failed");
            }
        }
    }

    private void NetworkTick(TimeSpan now, CancellationToken ct)
    {
        var currentUnixTimestamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        NetworkTick((now - _lastNetTick).TotalMilliseconds, currentUnixTimestamp, ct);
        _lastNetTick = now;
    }
}