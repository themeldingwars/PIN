using System;
using System.Collections.Generic;
using System.IO;
using Aero.Protocol;
using Serilog.Core;
using Serilog.Events;

namespace GameServer;

/// <summary>
///     Holds the settings for the server`
/// </summary>
public class GameServerSettings
{
    [Flags]
    public enum LogOutput
    {
        None = 0,
        Console = 1,
        Seq = 2,
        File = 4,
    }

    /// <summary>
    ///     The log level to use for the logger. Any messages below this level won't be printed to console.
    /// </summary>
    public LogEventLevel? LogLevel { get; set; } = LogEventLevel.Debug;

    /// <summary>
    ///     Comma separated list of log outputs to use: Console, Files, Seq
    /// </summary>
    public LogOutput LogOutputs { get; set; } = LogOutput.Console;

    public LoggingLevelSwitch LevelSwitch { get; set; } = new();

    /// <summary>
    ///     Per sink log levels, the Seq address and the per system minimum levels
    /// </summary>
    public LogSettings Logging { get; set; } = new();

    /// <summary>
    ///    UDP port the game server should be listening on
    /// </summary>
    public ushort Port { get; set; } = 25001;

    /// <summary>
    ///    Optional URL for an HTTP health endpoint that reports whether the server accepts connections, e.g. "http://localhost:25081/"
    /// </summary>
    public string HealthUrl { get; set; } = string.Empty;

    /// <summary>
    ///    Firefall client version this server instance serves. Used to resolve the network protocol.
    /// </summary>
    public string ClientVersion { get; set; } = "1962";

    /// <summary>
    ///    Firefall client environment this server instance serves. Used to resolve the network protocol.
    /// </summary>
    public string ClientEnvironment { get; set; } = "production";

    /// <summary>
    ///    Firefall client branch this server instance serves. Used to resolve the network protocol.
    /// </summary>
    public string ClientBranch { get; set; } = "prod";

    /// <summary>
    ///    GSS protocol version resolved from <see cref="ClientVersion" />, <see cref="ClientBranch" />, and <see cref="ClientEnvironment" /> at startup
    /// </summary>
    public GssVersion GssProtocolVersion { get; set; } = GssVersion.V67;

    /// <summary>
    ///    Matrix protocol version resolved from <see cref="ClientVersion" />, <see cref="ClientBranch" />, and <see cref="ClientEnvironment" /> at startup
    /// </summary>
    public MatrixVersion MatrixProtocolVersion { get; set; } = MatrixVersion.V26;

    /// <summary>
    ///    Address of RIN.InternalAPI's GRPC endpoint. Every login gets authorized through it, so the server doesn't start without one.
    /// </summary>
    public string GrpcChannelAddress { get; set; } = "http://localhost:5201";

    /// <summary>
    ///    Lets a login fall back to the hardcoded inventory and battleframe progression when RIN has nothing
    ///    for the character or cannot be reached. Off by default: a character whose persisted data cannot be
    ///    retrieved is rejected instead of being logged in with placeholder gear and levels.
    /// </summary>
    public bool AllowHardcodedCharacterData { get; set; }

    /// <summary>
    ///    File path to "clientdb.sd2" located in the "db" folder of the Firefall installation
    /// </summary>
    public string StaticDBPath { get; set; } = @"C:\Program Files\Steam\steamapps\common\Firefall\system\db\clientdb.sd2";

    /// <summary>
    ///    Directory path to the "maps" folder of the Firefall installation
    /// </summary>
    public string MapsPath { get; set; } = @"C:\Program Files\Steam\steamapps\common\Firefall\system\maps";

    /// <summary>
    ///    Directory path to the "assetdb" folder of the Firefall installation
    /// </summary>
    public string AssetDBPath { get; set; } = @"C:\Program Files\Steam\steamapps\common\Firefall\system\assetdb";

    /// <summary>
    ///    Directory path for collision cache files (.bincache, .rbcache). The cache can be pregenerated with the CollisionGenerator tool.
    /// </summary>
    public string CachePath { get; set; } = string.Empty;

    /// <summary>
    ///    Zone for characters without a known last zone. Its shard is created at startup.
    /// </summary>
    public uint ZoneId { get; set; } = 448;

    public bool IgnoreLastZone { get; set; }

    /// <summary>
    ///    Comma separated zone ids whose shards are created at startup, e.g. "1030,162". Other zones get a shard on first use.
    /// </summary>
    public string PreloadZones { get; set; } = string.Empty;

    /// <summary>
    ///    The content folder with the zones' deployables, outposts and so on, relative to the GameServer's folder unless absolute.
    /// </summary>
    public string ContentPath { get; set; } = "Content";

    /// <summary>
    ///    Reload content files when they change, for development. Deployables, regions and spawn tables change right away, the other kinds after a restart.
    /// </summary>
    public bool WatchContent { get; set; }

    /// <summary>
    ///    Enable loading zone collision data
    /// </summary>
    public bool LoadMapsCollision { get; set; }

    /// <summary>
    ///    Enable loading entities on zone startup
    /// </summary>
    public bool LoadZoneEntities { get; set; } = true;

    /// <summary>
    ///    Force reload zone from source files, bypassing cache.
    /// </summary>
    public bool ForceReloadZone { get; set; }

    public bool SplitNewEden { get; set; } = true;

    public bool ShareChunkCollision { get; set; } = true;

    /// <summary>
    ///    Seconds without a datagram from a client before the server drops its connection.
    /// </summary>
    public double ClientTimeoutSeconds { get; set; } = 60;

    /// <summary>
    ///    Batch multiple outgoing game messages into a single packet (up to the MTU budget).
    /// </summary>
    public bool BatchOutgoingPackets { get; set; } = true;

    /// <summary>
    ///    NPCs steer around each other instead of pathing through one another.
    /// </summary>
    public bool CrowdNavigation { get; set; } = true;

    /// <summary>
    ///    How strongly crowd agents push apart from neighbours that are not on a collision course.
    /// </summary>
    public float CrowdSeparationWeight { get; set; } = 1f;

    /// <summary>
    ///    How far an NPC may stand from the walkable navmesh and still be driven by the crowd.
    /// </summary>
    public float CrowdMaxMeshGap { get; set; } = 5f;

    public bool CrowdObstacles { get; set; } = true;

    public bool NavMeshBodyHeightCap { get; set; } = true;

    public bool NavMeshStreaming { get; set; } = true;

    public bool NavMeshFlyers { get; set; }

    public bool NavMeshClimbers { get; set; }

    public bool NavMeshDropLinks { get; set; } = true;

    public float NavMeshUnloadSeconds { get; set; } = 60f;

    /// <summary>
    ///    Detailed per-step crowd diagnostics: the periodic "Crowd step" cadence line and the per-NPC "steer"
    ///    trace. Off by default: both fire on the movement cadence and flood the log on a busy zone.
    /// </summary>
    public bool CrowdDebugLogging { get; set; }

    /// <summary>
    ///    Enable the in-process physics debug renderer.
    /// </summary>
    public bool EnablePhysicsDebugRenderer { get; set; }

    /// <summary>
    ///    Frame rate cap for the physics debug renderer window.
    /// </summary>
    public int PhysicsDebugRendererFrameRate { get; set; } = 60;

    /// <summary>
    ///     Lists the settings the server can't run with, empty when there are none.
    /// </summary>
    public List<string> Validate()
    {
        var problems = new List<string>();

        if (!IsHttpAddress(GrpcChannelAddress))
        {
            problems.Add($"GrpcChannelAddress '{GrpcChannelAddress}' isn't an http or https address of RIN.InternalAPI, which authorizes every login");
        }

        if (!File.Exists(StaticDBPath))
        {
            problems.Add($"StaticDBPath '{StaticDBPath}' doesn't point to the client's clientdb.sd2");
        }

        if (!Directory.Exists(MapsPath))
        {
            problems.Add($"MapsPath '{MapsPath}' doesn't point to the client's maps folder");
        }

        if (!Directory.Exists(AssetDBPath))
        {
            problems.Add($"AssetDBPath '{AssetDBPath}' doesn't point to the client's assetdb folder");
        }

        var contentPath = Path.GetFullPath(ContentPath, AppContext.BaseDirectory);
        if (!Directory.Exists(contentPath))
        {
            problems.Add($"ContentPath '{ContentPath}' doesn't exist, looked in {contentPath}");
        }

        if (Port == 0)
        {
            problems.Add("Port is 0, the client needs a fixed port to connect to");
        }

        if (!string.IsNullOrWhiteSpace(HealthUrl) && !IsHttpAddress(HealthUrl))
        {
            problems.Add($"HealthUrl '{HealthUrl}' isn't an http or https address");
        }

        if (LogOutputs.HasFlag(LogOutput.Seq) && !IsHttpAddress(Logging.SeqServerUrl))
        {
            problems.Add($"Logging:SeqServerUrl '{Logging.SeqServerUrl}' isn't an http or https address, but the Seq output is on");
        }

        if (ClientTimeoutSeconds <= 0)
        {
            problems.Add($"ClientTimeoutSeconds is {ClientTimeoutSeconds}, it has to be more than 0 or every client gets dropped right away");
        }

        return problems;
    }

    private static bool IsHttpAddress(string address)
    {
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>
    ///     Log settings that only apply to a single sink
    /// </summary>
    public class LogSettings
    {
        /// <summary>
        ///     Minimum level for the console sink, falls back to <see cref="GameServerSettings.LogLevel" />
        /// </summary>
        public LogEventLevel? Console { get; set; }

        /// <summary>
        ///     Minimum level for the rolling file sinks, falls back to <see cref="GameServerSettings.LogLevel" />
        /// </summary>
        public LogEventLevel? File { get; set; }

        /// <summary>
        ///     Minimum level for the Seq sink, falls back to <see cref="GameServerSettings.LogLevel" />
        /// </summary>
        public LogEventLevel? Seq { get; set; }

        /// <summary>
        ///     Address of the Seq server to write to
        /// </summary>
        public string SeqServerUrl { get; set; } = "http://localhost:5341";

        /// <summary>
        ///     Minimum level per log system. Events of that system below the level are dropped for every sink.
        /// </summary>
        public Dictionary<string, LogEventLevel> SystemLevels { get; set; } = new();
    }
}