using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net;
using System.Threading;
using AeroMessages.Control;
using AeroMessages.GSS.Generic;
using GameServer.Enums;
using GameServer.Extensions;
using GameServer.Handlers;
using Serilog;
using Serilog.Events;
using Shared.Udp;

namespace GameServer.Protocol;

public class NetworkClient : INetworkClient
{
    protected readonly ILogger Logger;

    // UDP + IP overhead, matching the budget used by Channel. A datagram payload is the
    // socket id plus zero or more game-message sub-packets; keep the whole thing under MTU.
    private const int _protocolHeaderSize = 80;
    private const int _socketIdSize = 4;
    private const int _maxDatagramPayload = PacketServer.MTU - _protocolHeaderSize;

    // A view message that reaches the client before the view's keyframe makes it ask for the keyframe again
    private static readonly ChannelType[] _sendOrder = [ChannelType.Control, ChannelType.Matrix, ChannelType.ReliableGss, ChannelType.UnreliableGss];

    private readonly List<Memory<byte>> _outgoingBatch = [];
    private readonly object _networkTickLock = new();
    private bool _batchOutgoing;

    protected internal NetworkClient(IPEndPoint endPoint, uint socketId, ILogger logger)
    {
        Logger = logger;
        SocketId = socketId;
        RemoteEndpoint = endPoint;
        NetClientStatus = ClientStatus.Unknown;
        NetLastActive = DateTime.UtcNow;
    }

    public ClientStatus NetClientStatus { get; internal set; }
    public uint SocketId { get; }
    public IPEndPoint RemoteEndpoint { get; }
    public DateTime NetLastActive { get; private set; }
    public DateTime? NetClosedAt { get; private set; }
    public ImmutableDictionary<ChannelType, Channel> NetChannels { get; private set; }
    public IShard AssignedShard { get; private set; }
    public IPlayer Player { get; private set; }
    public ViewSync Views { get; } = new();

    protected IPacketSender Sender { get; private set; }

    public void Init(IPlayer player, IShard shard, IPacketSender sender)
    {
        Player = player;
        Sender = sender;
        NetClientStatus = ClientStatus.Connecting;
        AssignedShard = shard;
        _batchOutgoing = shard.Settings.BatchOutgoingPackets;

        NetChannels = Channel.GetChannels(this, Logger, AssignedShard.Settings.GssProtocolVersion, AssignedShard.Settings.MatrixProtocolVersion).ToImmutableDictionary();

        NetChannels[ChannelType.Control].PacketAvailable += Control_PacketAvailable;
        NetChannels[ChannelType.Matrix].PacketAvailable += packet => MatrixRouter.Handle(packet, this, AssignedShard);
        NetChannels[ChannelType.ReliableGss].PacketAvailable += packet => GssRouter.Handle(packet, this, AssignedShard);
        NetChannels[ChannelType.UnreliableGss].PacketAvailable += packet => GssRouter.Handle(packet, this, AssignedShard);
    }

    public void AssignShard(IShard shard)
    {
        AssignedShard = shard;
    }

    public void HandlePacket(ReadOnlyMemory<byte> data, Packet packet)
    {
        AssignedShard?.Metrics.Received(packet.PacketData.Length);

        if (NetClientStatus == ClientStatus.Connecting)
        {
            NetClientStatus = ClientStatus.Connected; // the connection must have been established in order to receive a packet, so we must now be connected
        }

        if (NetClientStatus != ClientStatus.Connected && NetClientStatus != ClientStatus.Idle)
        {
            return; // can't do anything if we're not ready yet!
        }

        var index = 0;
        while (index + GamePacketHeader.Size <= data.Length)
        {
            var header = GamePacketHeader.Read(data.Span.Slice(index, GamePacketHeader.Size));

            if (header.Length < GamePacketHeader.Size || data.Length < header.Length + index)
            {
                break;
            }

            var gamePacket = new GamePacket(header, data.Slice(index + GamePacketHeader.Size, header.Length - GamePacketHeader.Size), packet.Received);

            // Logger.Verbose("-> {0} = R:{1} S:{2} L:{3}", header.Channel, header.ResendCount, header.IsSplit, header.Length);
            NetChannels[header.Channel].HandlePacket(gamePacket);

            index += header.Length;
        }

        NetLastActive = DateTime.UtcNow;
        AssignedShard?.Wake();
    }

    public virtual void NetworkTick(double deltaTime, ulong currentTime, CancellationToken ct)
    {
        // An instance transfer hands the client to the target shard from within this, and the senders aren't safe to
        // flush from two threads
        lock (_networkTickLock)
        {
            // A client that crashed or lost its connection never sends CloseConnection
            var timeout = TimeSpan.FromSeconds(AssignedShard.Settings.ClientTimeoutSeconds);
            if (NetClosedAt == null && DateTime.UtcNow - NetLastActive > timeout)
            {
                Close($"nothing received for {timeout.TotalSeconds} s");
                return;
            }

            foreach (var channel in NetChannels.Values)
            {
                channel.Process(ct);
            }

            foreach (var channelType in _sendOrder)
            {
                NetChannels[channelType].Flush();
            }

            NetChannels[ChannelType.ReliableGss].FlushHeldBack();

            FlushOutgoing();
        }
    }

    /// <summary>
    ///     Takes the player off its shard. A second call does nothing.
    /// </summary>
    /// <param name="reason">Why the connection ended, for the log</param>
    public void Close(string reason)
    {
        if (NetClosedAt != null)
        {
            return;
        }

        Logger.Information("Closing socket {SocketId} ({RemoteEndpoint}): {Reason}", SocketId, RemoteEndpoint, reason);
        NetClosedAt = DateTime.UtcNow;
        NetClientStatus = ClientStatus.Disconnecting;

        if (this is INetworkPlayer player)
        {
            // A crash or a lost connection never sends RequestLogout, and the character has to be saved before it leaves
            try
            {
                player.SaveSession();
                FriendsList.ReportOffline(player);
            }
            finally
            {
                // Otherwise a failed save keeps the character in the world, and its logins get refused
                AssignedShard?.MigrateOut(player);
            }
        }
    }

    public void SendDebugChat(string message)
    {
        if (AssignedShard != null)
        {
            foreach (var chunk in SplitChatMessage(message ?? string.Empty))
            {
                AssignedShard.Chat.SendToPlayer(chunk, ChatChannel.Debug, this);
            }
        }
    }

    public void SendDebugLog(string message)
    {
        if (AssignedShard != null)
        {
            if (message.Length > 200)
            {
                List<string> splits = SplitConsoleMessage(message);
                foreach (var split in splits)
                {
                    var response = new TempConsoleMessage()
                    {
                        ConsoleNoticeMessage = split,
                        ConsoleCommand = string.Empty,
                        ChatNotification = string.Empty,
                        DebugReportArgType = string.Empty,
                        DebugReportArgData = string.Empty,
                    };
                    NetChannels[ChannelType.UnreliableGss].SendMessage(response, AssignedShard.InstanceId);
                }
            }
            else
            {
                var response = new TempConsoleMessage()
                {
                    ConsoleNoticeMessage = message,
                    ConsoleCommand = string.Empty,
                    ChatNotification = string.Empty,
                    DebugReportArgType = string.Empty,
                    DebugReportArgData = string.Empty,
                };
                NetChannels[ChannelType.UnreliableGss].SendMessage(response, AssignedShard.InstanceId);
            }
        }
    }

    public void Send(Memory<byte> packet)
    {
        if (NetClientStatus == ClientStatus.Disconnecting || NetClientStatus == ClientStatus.Aborted)
        {
            return;
        }

        if (_batchOutgoing)
        {
            _outgoingBatch.Add(packet);
            return;
        }

        SendDatagram(packet);
    }

    public void SendAck(ChannelType forChannel, ushort forSequenceNumber, DateTime? received = null)
    {
        if (forChannel != ChannelType.Matrix && forChannel != ChannelType.ReliableGss)
        {
            return;
        }

        if (Logger.IsEnabled(LogEventLevel.Verbose))
        {
            if (received != null)
            {
                Logger.Verbose("<-- {Channel} Ack for {SeqNum} on {ForChannel} after {ElapsedTime}ms.", ChannelType.Control, forSequenceNumber, forChannel, (DateTime.UtcNow - received.Value).TotalMilliseconds);
            }
            else
            {
                Logger.Verbose("<-- {Channel} Ack for {SeqNum} on {ForChannel}.", ChannelType.Control, forSequenceNumber, forChannel);
            }
        }

        var nextSeqNum = unchecked((ushort)(forSequenceNumber + 1));
        if (forChannel == ChannelType.Matrix)
        {
            NetChannels[ChannelType.Control].SendMessage(new MatrixAck { NextSeqNum = nextSeqNum, AckForNum = forSequenceNumber });
        }
        else
        {
            NetChannels[ChannelType.Control].SendMessage(new GSSAck { NextSeqNum = nextSeqNum, AckForNum = forSequenceNumber });
        }
    }

    private static List<string> SplitChatMessage(string message)
    {
        const int maxLineLength = 200;
        List<string> chunks = [];
        foreach (var line in message.Split('\n'))
        {
            var remaining = line.TrimEnd('\r');
            do
            {
                var length = Math.Min(remaining.Length, maxLineLength);
                chunks.Add(remaining[..length]);
                remaining = remaining[length..];
            }
            while (remaining.Length > 0);
        }

        return chunks;
    }

    private void Control_PacketAvailable(GamePacket packet)
    {
        if (packet.BytesRemaining < 1)
        {
            Logger.Warning("---> Truncated Control packet: {PacketBytes} bytes", packet.TotalBytes);
            return;
        }

        var messageId = (ControlPacketType)packet.ReadByte();
        if (Logger.IsEnabled(LogEventLevel.Verbose))
        {
            Logger.Verbose("--> {Channel}: MsgID = {Message} ({MessageId})", ChannelType.Control, messageId, (byte)messageId);
        }

        switch (messageId)
        {
            case ControlPacketType.CloseConnection:
                if (this is INetworkPlayer player)
                {
                    player.LoggedOut = true;
                }

                Close("the client closed the connection");
                break;
            case ControlPacketType.MatrixAck:
                if (packet.BytesRemaining >= 4)
                {
                    var matrixAck = packet.Unpack<MatrixAck>();
                    HandleAck(ChannelType.Matrix, matrixAck.AckForNum, matrixAck.AdditionalAcks);
                }

                break;
            case ControlPacketType.ReliableGSSAck:
                if (packet.BytesRemaining >= 4)
                {
                    var gssAck = packet.Unpack<GSSAck>();
                    HandleAck(ChannelType.ReliableGss, gssAck.AckForNum, gssAck.AdditionalAcks);
                }

                break;
            case ControlPacketType.TimeSyncRequest:
                if (packet.BytesRemaining < sizeof(ulong))
                {
                    Logger.Warning("---> Truncated TimeSyncRequest: {PacketBytes} bytes", packet.TotalBytes);
                    break;
                }

                var timeSyncRequestPackage = packet.Unpack<TimeSyncRequest>();
                NetChannels[ChannelType.Control].SendMessage(new TimeSyncResponse()
                {
                    ClientTime = timeSyncRequestPackage.ClientTime,
                    ServerTime = unchecked(AssignedShard.CurrentTimeLong * 1000)
                });
                break;
            case ControlPacketType.MTUProbe:
                // TODO: ???
                break;
            default:
                Logger.Warning("---> Unrecognized Control Packet {Message} ({MessageId:X2})!!!", messageId, (byte)messageId);
                Logger.Warning(">  {PacketData}", BitConverter.ToString(packet.PacketData.ToArray()).Replace("-", " "));
                break;
        }
    }

    private void HandleAck(ChannelType forChannel, ushort ackForNum, ReadOnlySpan<byte> additionalAcks)
    {
        Logger.Verbose("--> {Channel} Ack for {AckForNum} on {ForChannel}.", ChannelType.Control, ackForNum, forChannel);

        Span<ushort> selective = stackalloc ushort[additionalAcks.Length / 2];
        for (var i = 0; i < selective.Length; i++)
        {
            selective[i] = BinaryPrimitives.ReadUInt16BigEndian(additionalAcks[(i * 2)..]);
        }

        NetChannels[forChannel].HandleAck(ackForNum, selective);
    }

    /// <summary>
    ///     Send a single game-message sub-packet as its own UDP datagram (socket id + sub-packet).
    ///     Used when <see cref="GameServerSettings.BatchOutgoingPackets" /> is disabled.
    /// </summary>
    /// <param name="packet">One framed game sub-packet: channel header, sequence number on sequenced channels, then the message body</param>
    private void SendDatagram(Memory<byte> packet)
    {
        var buffer = new byte[_socketIdSize + packet.Length];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, SocketId);
        packet.Span.CopyTo(buffer.AsSpan(_socketIdSize));

        Transmit(buffer);
    }

    /// <summary>
    ///     Flush any accumulated game-message sub-packets to the client, packing as many as fit
    ///     into each UDP datagram (socket id + sub-packets, capped at the MTU budget). Called once
    ///     at the end of <see cref="NetworkTick" />; all sub-packets were enqueued on the same thread.
    /// </summary>
    private void FlushOutgoing()
    {
        if (_outgoingBatch.Count == 0)
        {
            return;
        }

        var datagram = new byte[_maxDatagramPayload];
        BinaryPrimitives.WriteUInt32BigEndian(datagram, SocketId);
        var currentSize = _socketIdSize;

        foreach (var packet in _outgoingBatch)
        {
            if (currentSize + packet.Length > _maxDatagramPayload)
            {
                Transmit(datagram.AsMemory(0, currentSize));

                datagram = new byte[_maxDatagramPayload];
                BinaryPrimitives.WriteUInt32BigEndian(datagram, SocketId);
                currentSize = _socketIdSize;
            }

            packet.Span.CopyTo(datagram.AsSpan(currentSize));
            currentSize += packet.Length;
        }

        Transmit(datagram.AsMemory(0, currentSize));

        _outgoingBatch.Clear();
    }

    private void Transmit(Memory<byte> datagram)
    {
        AssignedShard?.Metrics.Sent(datagram.Length);
        Sender.SendAsync(datagram, RemoteEndpoint);
    }

    private List<string> SplitConsoleMessage(string input)
    {
        List<string> result = [];

        int index = 0;

        while (index < input.Length)
        {
            int endIndex = index + 700;
            if (endIndex >= input.Length)
            {
                endIndex = input.Length;
            }
            else
            {
                endIndex = FindSplitIndex(input, index, endIndex);
            }

            result.Add($"\n\n{input.Substring(index, endIndex - index).Trim()}");
            index = endIndex;
        }

        return result;
    }

    private int FindSplitIndex(string input, int startIndex, int endIndex)
    {
        // A newline before the start of this chunk would split at the same place again, forever
        int splitIndex = endIndex;
        while (splitIndex > startIndex)
        {
            if (input[splitIndex] == '\n')
            {
                return splitIndex + 1;
            }

            splitIndex--;
        }

        return endIndex;
    }
}