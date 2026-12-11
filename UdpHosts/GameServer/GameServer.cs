using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FauFau.Formats;
using GameServer.GRPC;
using GameServer.Protocol;
using GameServer.StaticDB;
using GameServer.Systems.Content;
using GameServer.Test;
using Serilog;
using Serilog.Events;
using Shared.Content.Spawns;
using Shared.Content.Zones;
using Shared.Udp;

namespace GameServer;

internal class GameServer : PacketServer, IShardManager
{
    private const int _socketIdSize = 4;
    private static readonly TimeSpan _gameTickRate = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan _closedClientGrace = TimeSpan.FromSeconds(10);

    // Long enough for the players an instance was made for to move in
    private static readonly TimeSpan _emptyInstanceLifetime = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<uint, INetworkPlayer> _clientMap;
    private readonly ConcurrentDictionary<uint, IShard> _shardsByZone;
    private readonly ConcurrentDictionary<IShard, CancellationTokenSource> _instances = new();
    private readonly ConcurrentDictionary<IShard, DateTime> _emptySince = new();
    private readonly Lock _shardCreationLock = new();

    private readonly ulong _serverId;
    private readonly ContentStore _content;
    private readonly GameServerSettings  _settings;

    private byte _nextShardIndex = 1;
    private CancellationToken _shardCancellation;
    private bool _isReady;

    public GameServer(GameServerSettings serverSettings,
                      ILogger logger)
        : base(serverSettings.Port, logger)
    {
        _clientMap = new ConcurrentDictionary<uint, INetworkPlayer>();
        _shardsByZone = new ConcurrentDictionary<uint, IShard>();

        _serverId = GenerateServerId();

        _settings = serverSettings;
        HealthUrl = serverSettings.HealthUrl;

        Logger.Information("Serving client {Environment}/{Branch} version {ClientVersion}: GSS protocol {GssVersion}, Matrix protocol {MatrixVersion}", serverSettings.ClientEnvironment, serverSettings.ClientBranch, serverSettings.ClientVersion, serverSettings.GssProtocolVersion, serverSettings.MatrixProtocolVersion);

        // The tables are copied into records, so the SDB is only needed while they load
        Logger.ForContext<SDBInterface>().Information("Reading from SDB {StaticDBPath}", serverSettings.StaticDBPath);
        using (var sdb = StaticDBView.Open(serverSettings.StaticDBPath))
        {
            SDBInterface.Init(sdb);
        }

        Logger.ForContext<SDBInterface>().Information("Reading custom data");
        CustomDBInterface.Init();

        _content = new ContentStore(serverSettings.ContentPath, Logger);
        _content.Load();
        if (serverSettings.WatchContent)
        {
            _content.ZoneChanged += OnZoneContentChanged;
            _content.SpawnTablesChanged += OnSpawnTablesChanged;
            _content.Watch();
        }

        Logger.ForContext(typeof(GRPCService)).Information("Initializing GRPC");
        GRPCService.Init(serverSettings.GrpcChannelAddress);
    }

    public IShard DefaultShard => _shardsByZone[_settings.ZoneId];

    public IEnumerable<IShard> Shards => _shardsByZone.Values.Concat(_instances.Keys);

    protected override bool IsReady => _isReady;

    public IShard GetOrCreateShard(uint zoneId)
    {
        if (_shardsByZone.TryGetValue(zoneId, out var shard))
        {
            return shard;
        }

        // Creating a shard loads the zone's collision, which can take a while, so only one gets built at a time
        lock (_shardCreationLock)
        {
            if (_shardsByZone.TryGetValue(zoneId, out shard))
            {
                return shard;
            }

            var shardId = NextShardId();
            Logger.Information("Creating shard {ShardId:X16} for zone {ZoneId}", shardId, zoneId);

            shard = new Shard(_gameTickRate, shardId, zoneId, _settings, _content, this, Logger);
            shard.Run(_shardCancellation);
            _shardsByZone[zoneId] = shard;

            return shard;
        }
    }

    public IShard CreateInstance(uint zoneId, InstanceOptions options = null)
    {
        lock (_shardCreationLock)
        {
            var shardId = NextShardId();
            Logger.Information("Creating instance {ShardId:X16} of zone {ZoneId}", shardId, zoneId);

            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shardCancellation);
            var shard = new Shard(_gameTickRate, shardId, zoneId, _settings, _content, this, Logger, options ?? new InstanceOptions());
            shard.Run(cancellation.Token);
            _instances[shard] = cancellation;

            return shard;
        }
    }

    public void CloseInstance(IShard instance)
    {
        _emptySince.TryRemove(instance, out _);
        if (_instances.TryRemove(instance, out var cancellation))
        {
            Logger.Information("Closing instance {ShardId:X16} of zone {ZoneId}", instance.InstanceId, instance.ZoneId);
            cancellation.Cancel();
            cancellation.Dispose();
        }
    }

    protected override void Startup(CancellationToken ct)
    {
        DataUtils.Init();
        LoginService.Init(this);
        InstanceTransfer.Init(this);

        _shardCancellation = ct;

        if (!TimerResolution.Raise())
        {
            Logger.Warning("Could not raise the timer resolution, shards may only tick every 15.6 ms (the Windows default) instead of every {TickMs} ms", _gameTickRate.TotalMilliseconds);
        }

        GetOrCreateShard(_settings.ZoneId);

        foreach (var zoneId in ParsePreloadZones(_settings.PreloadZones))
        {
            GetOrCreateShard(zoneId);
        }

        _ = ForgetClosedClientsAsync(ct);
        _ = CloseEmptyInstancesAsync(ct);

        if (_settings.GrpcChannelAddress != string.Empty)
        {
            _ = ListenGrpcAsync(ct);
        }

        _isReady = true;
        Logger.Information("Server is ready to accept connections.");
    }

    protected override void HandlePacket(Packet packet, CancellationToken ct)
    {
        if (Logger.IsEnabled(Serilog.Events.LogEventLevel.Verbose))
        {
            Logger.Verbose("[GAME] {RemoteEndpoint} sent {PacketLength} bytes.", packet.RemoteEndpoint, packet.PacketData.Length);
            Logger.Verbose(">  {PacketData}", BitConverter.ToString(packet.PacketData.ToArray()).Replace("-", " "));
        }

        if (packet.PacketData.Length < _socketIdSize)
        {
            Logger.Warning("[GAME] Ignoring runt datagram of {PacketLength} bytes from {RemoteEndpoint}.", packet.PacketData.Length, packet.RemoteEndpoint);
            return;
        }

        var client = RetrieveClient(packet);
        client?.HandlePacket(packet.PacketData[_socketIdSize..], packet);
    }

    /// <summary>
    ///     Generate the Server Id
    ///     TODO: Incorporate the Sql Node Number as per https://gist.github.com/SilentCLD/881839a9f45578f1618db012fc789a71
    /// </summary>
    private static ulong GenerateServerId()
    {
        Span<byte> ranSpan = stackalloc byte[8];
        new Random().NextBytes(ranSpan.Slice(2, 6));
        return BinaryPrimitives.ReadUInt64LittleEndian(ranSpan);
    }

    private IEnumerable<uint> ParsePreloadZones(string preloadZones)
    {
        foreach (var part in preloadZones.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (uint.TryParse(part, out var zoneId) && DataUtils.TryGetZone(zoneId, out _))
            {
                yield return zoneId;
            }
            else
            {
                Logger.Warning("Ignoring unknown preload zone {Zone}", part);
            }
        }
    }

    // The shard index is a byte of the id, so it's recycled once a closed instance freed it
    private ulong NextShardId()
    {
        var used = Shards.Select(shard => (byte)(shard.InstanceId >> 8)).ToHashSet();
        for (var attempt = 0; attempt < 255; attempt++)
        {
            var index = _nextShardIndex++;
            if (index != 0 && !used.Contains(index))
            {
                return _serverId | ((ulong)index << 8) | (byte)GuidService.AdditionalTypes.Instance;
            }
        }

        throw new InvalidOperationException("Every shard index is in use");
    }

    private INetworkClient RetrieveClient(Packet packet)
    {
        var socketId = BinaryPrimitives.ReadUInt32BigEndian(packet.PacketData.Span);

        if (_clientMap.TryGetValue(socketId, out var knownClient))
        {
            // Another client got the same socket id or someone guessed it, either way it isn't this connection
            if (!knownClient.RemoteEndpoint.Equals(packet.RemoteEndpoint))
            {
                Logger.Debug("Ignoring a datagram for socket {SocketId} from {RemoteEndpoint}, the socket belongs to {Owner}", socketId, packet.RemoteEndpoint, knownClient.RemoteEndpoint);
                return null;
            }

            return knownClient;
        }

        var newClient = new NetworkPlayer(packet.RemoteEndpoint, socketId, Logger);

        if (!_isReady)
        {
            var rejected = new NetworkClient(packet.RemoteEndpoint, socketId, Logger);
            rejected.NetClientStatus = ClientStatus.Aborted;
            Logger.Information("Rejected connection from {Endpoint} — server not ready.", packet.RemoteEndpoint);
            return rejected;
        }

        // New connections join the default shard, and move to the shard of their character's zone when they log in
        var client = _clientMap.GetOrAdd(socketId, newClient);
        if (ReferenceEquals(client, newClient))
        {
            DefaultShard.MigrateIn(client);
        }

        return client;
    }

    private void OnZoneContentChanged(ZoneContent before, ZoneContent after)
    {
        if (_shardsByZone.TryGetValue(after.ZoneId, out var shard))
        {
            shard.Post(() =>
            {
                shard.EntityMan.ApplyContentChanges(before, after);
                shard.Population.ApplyContentChanges(before, after);
            });
        }
    }

    private void OnSpawnTablesChanged(IReadOnlyDictionary<string, SpawnTable> before, IReadOnlyDictionary<string, SpawnTable> after)
    {
        foreach (var shard in _shardsByZone.Values)
        {
            shard.Post(() => shard.Population.ApplySpawnTableChanges(before, after));
        }
    }

    private async Task ForgetClosedClientsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var now = DateTime.UtcNow;
                foreach (var entry in _clientMap)
                {
                    if (entry.Value.NetClosedAt is { } closedAt && now - closedAt > _closedClientGrace)
                    {
                        _clientMap.TryRemove(entry);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    // Nobody finds an instance by its zone, so once everyone left it stays empty
    private async Task CloseEmptyInstancesAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var now = DateTime.UtcNow;
                foreach (var instance in _instances.Keys)
                {
                    if (instance.Clients.Count > 0)
                    {
                        _emptySince.TryRemove(instance, out _);
                    }
                    else if (now - _emptySince.GetOrAdd(instance, now) >= _emptyInstanceLifetime)
                    {
                        // On its own thread, from here the token could be disposed while the shard waits on its handle
                        instance.Post(() =>
                        {
                            if (instance.Clients.Count == 0)
                            {
                                CloseInstance(instance);
                            }
                        });
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ListenGrpcAsync(CancellationToken ct)
    {
        var logger = Logger.ForContext(typeof(GRPCService));

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var connect = GRPCService.ConnectAsync(ct);
                if (await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(2), ct)) != connect)
                {
                    logger.Warning("Waiting for RIN's InternalAPI at {Address}", GRPCService.Address);
                }

                await connect;
                logger.Information("Connected to RIN's InternalAPI at {Address}", GRPCService.Address);

                await GRPCService.ListenAsync(this, ct);

                // RIN ends the stream when it shuts down, and when a command hits a database error
                logger.Warning("RIN's InternalAPI closed the GRPC stream, reconnecting in 30 seconds");
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                GRPCService.LogFailure(logger, LogEventLevel.Warning, e, "Lost the GRPC stream to RIN, reconnecting in 30 seconds");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.Information("Closed the GRPC stream to RIN");
    }
}