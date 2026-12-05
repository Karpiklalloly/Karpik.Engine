using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Composition;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Karpik.Engine.Core;
using Karpik.Engine.Shared.Network.Core;
using LiteNetLib;
using LiteNetLib.Utils;
using Microsoft.Extensions.Logging;
using DeliveryMethod = Karpik.Engine.Shared.Network.Core.DeliveryMethod;
using WireDelivery = LiteNetLib.DeliveryMethod;

namespace Karpik.Engine.Shared.Network.LiteNetLib;

[Export(typeof(INetworkManager))]
[ServiceRegistration(ModuleScope.Simulation, ServiceLifetime.Singleton)]
public class LiteNetLibNetworkManager : IRevisionTransitionNetwork, INetworkAdmission
{
    // Envelope types apply only after both ends negotiate v1; legacy application bytes are not reserved.
    private const byte RevisionGameplay = 3;
    private const byte RevisionControl = 4;
    internal const int GameplayHeaderBytes = 1 + sizeof(long);
    private const int ControlHeaderBytes = 2 + 2 * sizeof(long);
    private const int MaxControlPayloadBytes = IRevisionTransitionNetwork.MaxControlPayloadBytes;

    /// <summary>Capability marker this client appends after the key when admission is armed.</summary>
    public const string AdmissionCapabilityMarker = LiteNetLibAdmissionWire.Marker;

    public event INetworkManager.NetworkEventHandler? NetworkReceiveEvent;
    public event INetworkManager.PeerConnectionEventHandler? PeerConnectedEvent;
    public event INetworkManager.PeerDisconnectionEventHandler? PeerDisconnectedEvent;
    public event INetworkManager.ConnectionRequestEventHandler? ConnectionRequestEvent;
    public event IRevisionTransitionNetwork.RevisionControlHandler? RevisionControlReceived;
    public event INetworkManager.PeerConnectionEventHandler? PeerAdmittedEvent;
    public event INetworkAdmission.AdmissionRejectedHandler? PeerAdmissionRejectedEvent;

    private readonly NetManager _manager;
    private readonly EventBasedNetListener _listener;
    private readonly ConcurrentDictionary<NetPeer, LiteNetLibPeer> _peers = new(ReferenceEqualityComparer.Instance);
    // Topology changes only on the pump owner; iteration adds no broadcast lock or allocations.
    private readonly List<LiteNetLibPeer> _gameplayPeers = new();
    // Dense Awaiting roster: the only per-poll work for admission is this list.
    private readonly List<LiteNetLibPeer> _awaitingPeers = new();
    private readonly Queue<(LiteNetLibPeer Peer, DisconnectInfo Info)> _pendingDisconnects = new();
    private readonly LiteNetLibReader _gameplayReader = new();
    private readonly LiteNetLibWriter _systemWriter = new(new NetDataWriter());
    private readonly ILogger<LiteNetLibNetworkManager>? _log;
    private NetworkAdmissionState? _admissionState;
    private long _protocolSchemaHash;
    private long _initialRevision;
    private long _admissionTimeoutTicks;
    private bool _admissionConfigured;
    private bool _admissionIsServer;
    private bool _sendOpen = true;
    private bool _receiveOpen = true;
    private bool _polling;
    private bool _disposed;
    private bool _shuttingDown;

    public LiteNetLibNetworkManager(ILogger<LiteNetLibNetworkManager>? log = null)
    {
        _log = log;
        _listener = new EventBasedNetListener();
        _listener.NetworkReceiveEvent += OnNetworkReceive;
        _listener.PeerConnectedEvent += OnPeerConnected;
        _listener.PeerDisconnectedEvent += OnPeerDisconnected;
        _listener.ConnectionRequestEvent += OnConnectionRequest;
        _manager = new NetManager(_listener);
    }

    public long GameplayRevision { get; private set; }
    public bool GameplaySendingEnabled => _sendOpen;
    public bool GameplayReceivingEnabled => _receiveOpen;
    private bool RevisionEnabled => _initialRevision != 0;
    // Only the existing startup handshake is known here. A new live revision has no join contract in WP-05A.
    private bool _revisionCohortReserved;
    private bool CanHandshake => _sendOpen && _receiveOpen && GameplayRevision == _initialRevision && !_revisionCohortReserved;

    /// <summary>Arms admission before Start/Connect; an unconfigured manager keeps the exact legacy bytes and behaviour.</summary>
    public bool AdmissionArmed => _admissionConfigured;

    public bool TryConfigureAdmission(NetworkAdmissionState? state, bool isServer, TimeSpan timeout)
    {
        if (_disposed || _manager.IsRunning || state is null || timeout <= TimeSpan.Zero) return false;
        _admissionState = state;
        _admissionIsServer = isServer;
        double ticks = timeout.TotalSeconds * Stopwatch.Frequency;
        // ponytail: saturate absurd timeouts instead of adding overflow handling everywhere.
        _admissionTimeoutTicks = ticks >= long.MaxValue ? long.MaxValue : (long)ticks;
        _admissionConfigured = true;
        _systemWriter.Writer.ResizeIfNeed(LiteNetLibAdmissionWire.FrameHeaderBytes + AdmissionCodec.MaxFrameBytes);
        return true;
    }

    public bool CanBeginRevisionTransition
    {
        get
        {
            if (!RevisionEnabled || !_manager.IsRunning || !_sendOpen || !_receiveOpen || _gameplayPeers.Count == 0)
                return false;
            // With admission a connected peer may still be awaiting: the dense admitted roster replaces the raw count.
            if (!_admissionConfigured && _gameplayPeers.Count != _manager.ConnectedPeersCount)
                return false;

            foreach (var peer in _gameplayPeers)
                if (peer.Admission != NetworkAdmissionStatus.Admitted ||
                    peer.WireMode != PeerWireMode.Revision ||
                    peer.RawPeer.ConnectionState != global::LiteNetLib.ConnectionState.Connected)
                    return false;
            return true;
        }
    }

    public IPeer? FirstPeer
    {
        get
        {
            if (!RevisionEnabled && !_admissionConfigured)
                return _manager.FirstPeer is { } raw && _peers.TryGetValue(raw, out var legacyPeer) ? legacyPeer : null;

            foreach (var peer in _gameplayPeers)
                if (peer.Admission == NetworkAdmissionStatus.Admitted &&
                    peer.RawPeer.ConnectionState == global::LiteNetLib.ConnectionState.Connected)
                    return peer;
            return null;
        }
    }

    public int GetFreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public void Start(int port)
    {
        if (_protocolSchemaHash == 0)
            throw new InvalidOperationException("A nonzero protocol schema must be configured before the network manager starts.");

        bool started = port == 0 ? _manager.Start() : _manager.Start(port);
        if (!started)
            throw new InvalidOperationException(port == 0
                ? "LiteNetLib failed to bind an available UDP port."
                : $"LiteNetLib failed to bind UDP port {port}.");
    }

    public void ConfigureProtocolSchema(long schemaHash)
    {
        if (schemaHash == 0)
            throw new ArgumentOutOfRangeException(nameof(schemaHash), "Protocol schema hash zero is reserved for an unconfigured manager.");
        if (_manager.IsRunning)
            throw new InvalidOperationException("The protocol schema must be configured before the network manager starts.");
        _protocolSchemaHash = schemaHash;
    }

    public void ConfigureRevisionTransitions(long initialRevision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(initialRevision);
        if (_manager.IsRunning)
            throw new InvalidOperationException("Revision transitions must be configured before the network manager starts.");

        _initialRevision = initialRevision;
        GameplayRevision = initialRevision;
        _systemWriter.Writer.ResizeIfNeed(ControlHeaderBytes + MaxControlPayloadBytes);
    }

    public bool TryReserveRevisionCohort(Span<IPeer> peers, out int count)
    {
        count = 0;
        if (_revisionCohortReserved || !CanBeginRevisionTransition || peers.Length < _gameplayPeers.Count) return false;
        // A frozen cohort cannot absorb peers that finish their exchange later: close those exchanges first.
        for (int i = _awaitingPeers.Count - 1; i >= 0 && i < _awaitingPeers.Count; i--)
            RejectPeer(_awaitingPeers[i], new AdmissionDecision(AdmissionReason.InvalidExchange, default));
        if (_gameplayPeers.Count == 0 || peers.Length < _gameplayPeers.Count) return false;
        foreach (var peer in _gameplayPeers) peers[count++] = peer;
        return _revisionCohortReserved = true;
    }

    public void ReleaseRevisionCohort() => _revisionCohortReserved = false;

    public bool TrySetGameplayGates(bool sendOpen, bool receiveOpen)
    {
        if (!RevisionEnabled || !_manager.IsRunning ||
            (_sendOpen && _receiveOpen && (!sendOpen || !receiveOpen) && !_revisionCohortReserved && !CanBeginRevisionTransition))
            return false;
        _sendOpen = sendOpen;
        _receiveOpen = receiveOpen;
        return true;
    }

    public bool TryAdvanceGameplayRevision(long expectedRevision, long nextRevision)
    {
        if (_sendOpen || _receiveOpen || GameplayRevision != expectedRevision || nextRevision <= expectedRevision)
            return false;
        GameplayRevision = nextRevision;
        return true;
    }

    public void Connect(string address, int port, string key)
    {
        if (!RevisionEnabled)
        {
            if (!_admissionConfigured)
            {
                _manager.Connect(address, port, key);
                return;
            }
            var legacyData = NetDataWriter.FromString(key);
            legacyData.Put(LiteNetLibAdmissionWire.MarkerBytes);
            _manager.Connect(address, port, legacyData);
            return;
        }
        if (!CanHandshake)
            throw new InvalidOperationException("The startup handshake is unavailable during or after a live revision change.");

        var data = NetDataWriter.FromString(key);
        data.Put(LiteNetLibAdmissionWire.RevisionMarkerBytes);
        if (_admissionConfigured) data.Put(LiteNetLibAdmissionWire.MarkerBytes);
        if (_manager.Connect(address, port, data) is { } raw && !_peers.ContainsKey(raw))
            GetPeer(raw).WireMode = PeerWireMode.AwaitingServerHandshake;
    }

    public void PollEvents()
    {
        if (_polling)
            throw new InvalidOperationException("The transport pump cannot be entered recursively.");
        _polling = true;
        try
        {
            FlushGameplayDisconnects();
            // One bounded sweep over the Awaiting roster; a timeout is a rejection, never an exception.
            SweepAdmissionTimeouts();
            _manager.PollEvents();
        }
        finally
        {
            _polling = false;
        }
    }

    public void Stop()
    {
        // No admission callback may run while the transport is torn down (FR-18).
        _shuttingDown = true;
        try
        {
            if (_manager.IsRunning)
            {
                _manager.DisconnectAll();
                _manager.Stop();
            }

            foreach (var entry in _peers)
            {
                var peer = entry.Value;
                peer.AdmissionQueued = false;
                peer.AdmissionNotified = false;
                peer.InGameplayRoster = false;
                ReleaseAdmissionBuffer(peer);
            }
            _peers.Clear();
            _gameplayPeers.Clear();
            _awaitingPeers.Clear();
            _pendingDisconnects.Clear();
            _sendOpen = _receiveOpen = true;
            GameplayRevision = _initialRevision;
            ReleaseRevisionCohort();
        }
        finally
        {
            _shuttingDown = false;
        }
    }

    public void SendToAll(IWriter writer, DeliveryMethod deliveryMethod)
    {
        if (!RevisionEnabled && !_admissionConfigured)
        {
            _manager.SendToAll(((LiteNetLibWriter)writer).GameplayPayload, (WireDelivery)deliveryMethod);
            return;
        }
        if (!_sendOpen)
            return;

        var packet = (LiteNetLibWriter)writer;
        var payload = packet.GameplayPayload;
        ReadOnlySpan<byte> revisionFrame = default;
        foreach (var peer in _gameplayPeers)
        {
            if (peer.Admission != NetworkAdmissionStatus.Admitted) continue;
            if (peer.WireMode != PeerWireMode.Revision)
                peer.RawPeer.Send(payload, (WireDelivery)deliveryMethod);
            else if (!payload.IsEmpty)
            {
                if (revisionFrame.IsEmpty) revisionFrame = packet.GetRevisionFrame(GameplayRevision);
                peer.RawPeer.Send(revisionFrame, 0, RevisionDelivery(deliveryMethod));
            }
        }
    }

    internal void SendGameplay(LiteNetLibPeer peer, IWriter writer, DeliveryMethod deliveryMethod)
    {
        // The gate is the same O(1) read in legacy and revision mode; unadmitted bytes are dropped, never queued.
        if (peer.Admission != NetworkAdmissionStatus.Admitted) return;
        if (RevisionEnabled && (!_sendOpen || !peer.SchemaValidated))
            return;
        var packet = (LiteNetLibWriter)writer;
        var payload = packet.GameplayPayload;
        if (peer.WireMode != PeerWireMode.Revision)
            peer.RawPeer.Send(payload, (WireDelivery)deliveryMethod);
        else if (!payload.IsEmpty)
            peer.RawPeer.Send(packet.GetRevisionFrame(GameplayRevision), 0, RevisionDelivery(deliveryMethod));
    }

    // The required lane is shared with control. Replaceable methods keep their independent delivery lanes.
    private static WireDelivery RevisionDelivery(DeliveryMethod method) =>
        method == DeliveryMethod.ReliableUnordered ? WireDelivery.ReliableOrdered : (WireDelivery)method;

    // Preserve the pinned writer's initial 64-byte payload capacity despite reserving framing space.
    public IWriter CreateWriter() => new LiteNetLibWriter(new NetDataWriter(true, 64 + GameplayHeaderBytes), reserveGameplayHeader: true);

    internal static void WriteGameplayHeader(Span<byte> frame, long revision)
    {
        frame[0] = RevisionGameplay;
        BinaryPrimitives.WriteInt64LittleEndian(frame[1..], revision);
    }

    public bool TrySendRevisionControl(IPeer peer, byte kind, long operationId, long revision, ReadOnlySpan<byte> payload)
    {
        if (kind == 0 || operationId <= 0 || revision <= 0 || payload.Length > MaxControlPayloadBytes ||
            peer is not LiteNetLibPeer target || target.Owner != this || !target.SchemaValidated ||
            target.Admission != NetworkAdmissionStatus.Admitted ||
            target.WireMode != PeerWireMode.Revision || target.RawPeer.ConnectionState != global::LiteNetLib.ConnectionState.Connected)
            return false;

        var writer = _systemWriter.Writer;
        writer.SetPosition(ControlHeaderBytes);
        var header = writer.Data.AsSpan(0, ControlHeaderBytes);
        header[0] = RevisionControl;
        header[1] = kind;
        BinaryPrimitives.WriteInt64LittleEndian(header[2..], operationId);
        BinaryPrimitives.WriteInt64LittleEndian(header[(2 + sizeof(long))..], revision);
        writer.Put(payload);
        target.RawPeer.Send(writer, 0, WireDelivery.ReliableOrdered);
        return true;
    }

    private void OnNetworkReceive(NetPeer rawPeer, NetPacketReader reader, byte channel, WireDelivery delivery)
    {
        if (!RevisionEnabled)
        {
            var peer = GetPeer(rawPeer);
            if (reader.AvailableBytes != 0)
            {
                byte legacyType = reader.PeekByte();
                if (legacyType == (byte)PacketType.Handshake)
                {
                    AcceptHandshake(peer, reader, channel, delivery);
                    reader.Recycle();
                    return;
                }
                if (_admissionConfigured && peer.Admission != NetworkAdmissionStatus.Admitted)
                {
                    HandleUnadmittedFrame(peer, reader, channel, delivery, legacyType);
                    reader.Recycle();
                    return;
                }
                if (peer.SchemaValidated)
                {
                    if (NetworkReceiveEvent is { } receive)
                        receive(peer, new LiteNetLibReader(reader), channel, (DeliveryMethod)delivery);
                    else
                        reader.Recycle();
                    return;
                }
            }
            rawPeer.Disconnect();
            reader.Recycle();
            return;
        }

        try
        {
            if (!_peers.TryGetValue(rawPeer, out var peer) || rawPeer.ConnectionState != global::LiteNetLib.ConnectionState.Connected)
                return;
            if (reader.AvailableBytes == 0)
            {
                rawPeer.Disconnect();
                return;
            }
            byte type = reader.PeekByte();
            if (type == (byte)PacketType.Handshake)
            {
                AcceptHandshake(peer, reader, channel, delivery);
                return;
            }
            if (!peer.SchemaValidated)
            {
                // Replaceable frames can overtake the schema echo; they are never proof of readiness.
                if (!IsReplaceable(delivery)) rawPeer.Disconnect();
                return;
            }
            if (_admissionConfigured && peer.Admission != NetworkAdmissionStatus.Admitted)
            {
                HandleUnadmittedFrame(peer, reader, channel, delivery, type);
                return;
            }

            if (peer.WireMode == PeerWireMode.Legacy)
            {
                DeliverGameplay(peer, reader, channel, delivery, 0);
                return;
            }
            if (channel != 0)
                return;
            if (type == RevisionControl)
            {
                if (delivery == WireDelivery.ReliableOrdered)
                    DeliverControl(peer, reader.PeekRemainingBytesSpan());
                return;
            }
            if (!_receiveOpen || type != RevisionGameplay || reader.AvailableBytes <= GameplayHeaderBytes ||
                delivery != WireDelivery.ReliableOrdered && !IsReplaceable(delivery))
                return;

            var revision = BinaryPrimitives.ReadInt64LittleEndian(reader.PeekRemainingBytesSpan()[1..]);
            if (revision != GameplayRevision)
                return;
            reader.SkipBytes(GameplayHeaderBytes);
            DeliverGameplay(peer, reader, channel, delivery, revision);
        }
        finally
        {
            reader.Recycle();
        }
    }

    private static bool IsReplaceable(WireDelivery delivery) => delivery is WireDelivery.Sequenced or WireDelivery.ReliableSequenced or WireDelivery.Unreliable;

    private void DeliverGameplay(LiteNetLibPeer peer, NetPacketReader reader, byte channel, WireDelivery delivery, long revision)
    {
        FlushGameplayDisconnects();
        if (peer.Admission != NetworkAdmissionStatus.Admitted) return;
        if (!_receiveOpen || NetworkReceiveEvent is not { } receive || (revision != 0 && revision != GameplayRevision))
            return;

        // A single borrowed adapter; only the scalar revision may escape to deferred work.
        _gameplayReader.Bind(reader, revision);
        try { receive(peer, _gameplayReader, channel, (DeliveryMethod)delivery); }
        finally { _gameplayReader.Bind(null, 0); }
    }

    private void DeliverControl(LiteNetLibPeer peer, ReadOnlySpan<byte> frame)
    {
        if (frame.Length < ControlHeaderBytes || frame.Length > ControlHeaderBytes + MaxControlPayloadBytes || frame[1] == 0)
            return;
        var operation = BinaryPrimitives.ReadInt64LittleEndian(frame[2..]);
        var revision = BinaryPrimitives.ReadInt64LittleEndian(frame[(2 + sizeof(long))..]);
        if (operation > 0 && revision > 0)
            RevisionControlReceived?.Invoke(peer, frame[1], operation, revision, frame[ControlHeaderBytes..]);
    }

    private void AcceptHandshake(LiteNetLibPeer peer, NetPacketReader reader, byte channel, WireDelivery delivery)
    {
        reader.GetByte();
        bool revisionHandshake = reader.AvailableBytes == 2 * sizeof(long);
        bool matchingShape = peer.WireMode switch
        {
            PeerWireMode.Revision => revisionHandshake,
            PeerWireMode.AwaitingServerHandshake => revisionHandshake || reader.AvailableBytes == sizeof(long),
            _ => reader.AvailableBytes == sizeof(long),
        };
        if (!matchingShape || (RevisionEnabled && (channel != 0 || delivery != WireDelivery.ReliableOrdered)) ||
            reader.GetLong() != _protocolSchemaHash ||
            (revisionHandshake && BinaryPrimitives.ReadInt64LittleEndian(reader.PeekRemainingBytesSpan()) != _initialRevision))
        {
            peer.RawPeer.Disconnect();
            return;
        }
        if (peer.SchemaValidated)
            return;

        FlushGameplayDisconnects();
        if (!CanHandshake)
        {
            peer.RawPeer.Disconnect();
            return;
        }
        if (peer.WireMode == PeerWireMode.AwaitingServerHandshake)
        {
            // The initiator does not choose the mode based on its own advertisement. Its echo
            // enters the reliable ordered lane before any gameplay the connected callback sends.
            peer.WireMode = revisionHandshake ? PeerWireMode.Revision : PeerWireMode.Legacy;
            SendHandshake(peer);
        }
        // The gate is installed before the connected callback, so nothing gameplay-shaped escapes it.
        if (_admissionConfigured && peer.Admission == NetworkAdmissionStatus.Awaiting && peer.AdmissionExchangeExpected)
            EnterAwaitingExchange(peer);
        peer.SchemaValidated = true;
        if (peer.Admission == NetworkAdmissionStatus.Admitted && (RevisionEnabled || _admissionConfigured))
            AddToGameplayRoster(peer);
        PeerConnectedEvent?.Invoke(peer);

        if (!_admissionConfigured) return;
        if (peer.Admission == NetworkAdmissionStatus.Admitted)
        {
            NotifyAdmitted(peer);
            return;
        }
        if (peer.Admission != NetworkAdmissionStatus.Awaiting) return;
        if (!peer.AdmissionExchangeExpected)
        {
            // A peer without the marker and an empty required set is admitted right here, without frames (FR-15).
            AdmitPeer(peer, announceDecision: false);
            return;
        }
        // A capable client sends exactly one request after its own base callback.
        if (!_admissionIsServer) SendAdmissionRequest(peer);
    }

    private void SendHandshake(LiteNetLibPeer peer)
    {
        NetworkSchemaHandshake.Write(_systemWriter, _protocolSchemaHash);
        var writer = _systemWriter.Writer;
        if (peer.WireMode == PeerWireMode.Revision)
        {
            BinaryPrimitives.WriteInt64LittleEndian(writer.Data.AsSpan(writer.Length), _initialRevision);
            writer.SetPosition(writer.Length + sizeof(long));
        }
        peer.RawPeer.Send(writer, 0, WireDelivery.ReliableOrdered);
    }

    private LiteNetLibPeer GetPeer(NetPeer peer)
    {
        if (_peers.TryGetValue(peer, out var wrapped))
            return wrapped;
        wrapped = new LiteNetLibPeer(this, peer);
        // An armed client owns the capability locally; its exchange starts only after base validation.
        if (_admissionConfigured && !_admissionIsServer)
        {
            wrapped.Admission = NetworkAdmissionStatus.Awaiting;
            wrapped.AdmissionExchangeExpected = true;
        }
        _peers.TryAdd(peer, wrapped);
        return wrapped;
    }

    private void OnPeerConnected(NetPeer rawPeer)
    {
        if (!CanHandshake)
        {
            rawPeer.Disconnect();
            return;
        }
        var peer = GetPeer(rawPeer);
        if (peer.WireMode != PeerWireMode.AwaitingServerHandshake)
            SendHandshake(peer);
    }

    private void OnPeerDisconnected(NetPeer rawPeer, DisconnectInfo info)
    {
        LiteNetLibPeer? peer = rawPeer is not null && _peers.TryGetValue(rawPeer, out var tracked) ? tracked : null;

        if (!_shuttingDown && _admissionConfigured && peer is not null && peer.Admission != NetworkAdmissionStatus.Admitted)
        {
            if (peer.Admission == NetworkAdmissionStatus.Awaiting && !_admissionIsServer && peer.SchemaValidated)
            {
                // The rejection may arrive only through the disconnect payload; parse it before recycle
                // and report at most once, ahead of PeerDisconnectedEvent. A peer that never passed the
                // base handshake is not an admission outcome and raises no event.
                AdmissionDecision decision = default;
                bool parsed = info.AdditionalData is { IsNull: false } rejection &&
                              AdmissionCodec.TryReadDecision(rejection.PeekRemainingBytesSpan(), out decision);
                if (!parsed) decision = new AdmissionDecision(AdmissionReason.InvalidExchange, default);
                peer.Admission = NetworkAdmissionStatus.Rejected;
                ExitAwaitingExchange(peer);
                NotifyRejected(peer, in decision);
            }
            else
            {
                ExitAwaitingExchange(peer);
            }
        }
        if (!RevisionEnabled)
        {
            try
            {
                if (rawPeer is not null && _peers.TryRemove(rawPeer, out var disconnected))
                {
                    disconnected.SchemaValidated = false;
                    RemoveFromGameplayRoster(disconnected);
                    PeerDisconnectedEvent?.Invoke(disconnected, new LiteNetLibDisconnectInfo(info));
                }
            }
            finally
            {
                if (info.AdditionalData is { IsNull: false } data) data.Recycle();
            }
            return;
        }

        // The deferred revision callback cannot retain the library's borrowed data.
        if (info.AdditionalData is { IsNull: false } additionalData) additionalData.Recycle();
        if (rawPeer is null || !_peers.TryRemove(rawPeer, out var removed) || !removed.SchemaValidated)
            return;
        removed.SchemaValidated = false;
        RemoveFromGameplayRoster(removed);
        _pendingDisconnects.Enqueue((removed, new DisconnectInfo { Reason = info.Reason, SocketErrorCode = info.SocketErrorCode }));
        FlushGameplayDisconnects();
    }

    private void FlushGameplayDisconnects()
    {
        while (_receiveOpen && _pendingDisconnects.TryDequeue(out var entry))
            PeerDisconnectedEvent?.Invoke(entry.Peer, new LiteNetLibDisconnectInfo(entry.Info));
    }

    private void OnConnectionRequest(ConnectionRequest request)
    {
        FlushGameplayDisconnects();
        if (!CanHandshake)
        {
            request.Reject();
            return;
        }
        ConnectionRequestEvent?.Invoke(new LiteNetLibConnectionRequest(this, request));
    }

    internal IPeer? AcceptIfKey(ConnectionRequest request, string key)
    {
        // Recheck in case the caller retained a request across a gate change.
        if (!CanHandshake)
        {
            request.Reject();
            return null;
        }

        RequestCapabilities capabilities = LiteNetLibAdmissionWire.ReadCapabilities(request.Data);
        if (_admissionConfigured && _admissionIsServer && !capabilities.HasAdmission() &&
            (_admissionState?.HasRequiredClientMods ?? false))
        {
            // Required mods cannot be compared without the marker: reject before the library accepts.
            request.Reject();
            return null;
        }

        if (request.AcceptIfKey(key) is not { } rawPeer)
            return null;
        var peer = GetPeer(rawPeer);
        // LiteNetLib consumes only the key string; older acceptors ignore the rest.
        if (RevisionEnabled && capabilities.HasRevision())
            peer.WireMode = PeerWireMode.Revision;
        if (_admissionConfigured)
        {
            // The gate stays closed until base validation; an unmarked peer is then admitted without frames.
            peer.Admission = NetworkAdmissionStatus.Awaiting;
            peer.AdmissionExchangeExpected = capabilities.HasAdmission();
        }
        return peer;
    }

    //  Admission exchange: one bounded request, one decision, never part of the gameplay lane.

    private void EnterAwaitingExchange(LiteNetLibPeer peer)
    {
        peer.Admission = NetworkAdmissionStatus.Awaiting;
        if (!peer.AdmissionQueued)
        {
            peer.AdmissionQueued = true;
            _awaitingPeers.Add(peer);
        }
        long now = Stopwatch.GetTimestamp();
        peer.AdmissionDeadline = _admissionTimeoutTicks >= long.MaxValue - now ? long.MaxValue : now + _admissionTimeoutTicks;
    }

    private void ExitAwaitingExchange(LiteNetLibPeer peer)
    {
        peer.AdmissionDeadline = 0;
        ReleaseAdmissionBuffer(peer);
        if (!peer.AdmissionQueued) return;
        peer.AdmissionQueued = false;
        int index = _awaitingPeers.IndexOf(peer);
        if (index < 0) return;
        int last = _awaitingPeers.Count - 1;
        if (index != last) _awaitingPeers[index] = _awaitingPeers[last];
        _awaitingPeers.RemoveAt(last);
    }

    private static void ReleaseAdmissionBuffer(LiteNetLibPeer peer)
    {
        if (peer.AdmissionRequestBuffer is not { } buffer) return;
        peer.AdmissionRequestBuffer = null;
        peer.AdmissionRequestTotal = 0;
        peer.AdmissionRequestReceived = 0;
        ArrayPool<byte>.Shared.Return(buffer);
    }

    private void SweepAdmissionTimeouts()
    {
        if (!_admissionConfigured || _awaitingPeers.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        for (int i = _awaitingPeers.Count - 1; i >= 0 && i < _awaitingPeers.Count; i--)
        {
            var peer = _awaitingPeers[i];
            if (peer.Admission != NetworkAdmissionStatus.Awaiting || peer.AdmissionDeadline > now) continue;
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
        }
    }

    private void AddToGameplayRoster(LiteNetLibPeer peer)
    {
        if (peer.InGameplayRoster) return;
        peer.InGameplayRoster = true;
        _gameplayPeers.Add(peer);
        if (RevisionEnabled) _pendingDisconnects.EnsureCapacity(_gameplayPeers.Count);
    }

    private void RemoveFromGameplayRoster(LiteNetLibPeer peer)
    {
        if (!peer.InGameplayRoster) return;
        peer.InGameplayRoster = false;
        _gameplayPeers.Remove(peer);
    }

    private void AdmitPeer(LiteNetLibPeer peer, bool announceDecision)
    {
        ExitAwaitingExchange(peer);
        peer.Admission = NetworkAdmissionStatus.Admitted;
        AddToGameplayRoster(peer);
        if (announceDecision && _admissionIsServer)
            SendAdmissionDecision(peer, new AdmissionDecision(AdmissionReason.Accepted, default));
        NotifyAdmitted(peer);
    }

    private void NotifyAdmitted(LiteNetLibPeer peer)
    {
        if (peer.AdmissionNotified) return;
        peer.AdmissionNotified = true;
        _log?.LogInformation("Admission accepted for peer {PeerId}: {Reason}.", peer.Id, AdmissionReason.Accepted);
        PeerAdmittedEvent?.Invoke(peer);
    }

    private void RejectPeer(LiteNetLibPeer peer, in AdmissionDecision decision)
    {
        if (peer.Admission == NetworkAdmissionStatus.Rejected) return;
        peer.Admission = NetworkAdmissionStatus.Rejected;
        ExitAwaitingExchange(peer);
        RemoveFromGameplayRoster(peer);
        NotifyRejected(peer, in decision);
        if (!_admissionIsServer)
        {
            peer.RawPeer.Disconnect();
            return;
        }
        // Ordered decision first, identical bytes in the disconnect payload as the fallback.
        SendAdmissionDecision(peer, in decision);
        DisconnectWithDecision(peer, in decision);
    }

    private void NotifyRejected(LiteNetLibPeer peer, in AdmissionDecision decision)
    {
        if (peer.AdmissionNotified) return;
        peer.AdmissionNotified = true;
        string? modId = ReadModId(in decision);
        _log?.LogWarning("Admission rejected for peer {PeerId}: {Reason} ({ModId}).", peer.Id, decision.Reason, modId ?? string.Empty);
        PeerAdmissionRejectedEvent?.Invoke(peer, decision.Reason, modId);
    }

    private static string? ReadModId(in AdmissionDecision decision)
    {
        if (decision.ModIdLength == 0) return null;
        Span<byte> id = stackalloc byte[AdmissionCodec.MaxModIdBytes];
        int length = decision.CopyModIdTo(id);
        return length == 0 ? null : Encoding.UTF8.GetString(id[..length]);
    }

    private void CompleteAdmission(LiteNetLibPeer peer, in AdmissionDecision decision)
    {
        if (peer.Admission != NetworkAdmissionStatus.Awaiting) return;
        if (_revisionCohortReserved && decision.Reason == AdmissionReason.Accepted)
        {
            // A frozen cohort cannot absorb a peer that finishes later.
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        if (decision.Reason == AdmissionReason.Accepted) AdmitPeer(peer, announceDecision: true);
        else RejectPeer(peer, in decision);
    }

    private void HandleUnadmittedFrame(LiteNetLibPeer peer, NetPacketReader reader, byte channel, WireDelivery delivery, byte type)
    {
        if (peer.Admission != NetworkAdmissionStatus.Awaiting) return;
        if (!peer.SchemaValidated)
        {
            // Base protocol validation precedes every admission byte (FR-16).
            if (_admissionIsServer) RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        if (type == LiteNetLibAdmissionWire.FrameType && channel == 0 && delivery == WireDelivery.ReliableOrdered)
        {
            HandleAdmissionFrame(peer, reader.PeekRemainingBytesSpan());
            return;
        }
        // A server treats any non-admission frame as a broken exchange; a client drops pre-decision
        // gameplay because another delivery lane can legally overtake the decision.
        if (_admissionIsServer) RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
    }

    private void HandleAdmissionFrame(LiteNetLibPeer peer, ReadOnlySpan<byte> frame)
    {
        if (frame.Length < LiteNetLibAdmissionWire.FrameHeaderBytes)
        {
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        byte kind = frame[1];
        ReadOnlySpan<byte> payload = frame[LiteNetLibAdmissionWire.FrameHeaderBytes..];
        if (_admissionIsServer)
        {
            if (kind != LiteNetLibAdmissionWire.RequestChunkKind)
            {
                RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
                return;
            }
            HandleAdmissionRequestChunk(peer, payload);
            return;
        }
        // Client: an unknown or malformed decision fails closed instead of leaving the exchange open.
        if (kind != LiteNetLibAdmissionWire.DecisionKind || !AdmissionCodec.TryReadDecision(payload, out var decision))
        {
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        CompleteAdmission(peer, in decision);
    }

    private void HandleAdmissionRequestChunk(LiteNetLibPeer peer, ReadOnlySpan<byte> payload)
    {
        if (!AdmissionCodec.TryReadRequestChunk(payload, out int total, out int offset, out ReadOnlySpan<byte> data))
        {
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        byte[]? buffer = peer.AdmissionRequestBuffer;
        if (buffer is null)
        {
            // The declared total is validated by the codec before the single bounded buffer is rented.
            if (offset != 0)
            {
                RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
                return;
            }
            buffer = ArrayPool<byte>.Shared.Rent(total);
            peer.AdmissionRequestBuffer = buffer;
            peer.AdmissionRequestTotal = total;
            peer.AdmissionRequestReceived = 0;
        }
        else if (total != peer.AdmissionRequestTotal || offset != peer.AdmissionRequestReceived)
        {
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }

        data.CopyTo(buffer.AsSpan(offset, data.Length));
        peer.AdmissionRequestReceived += data.Length;
        if (peer.AdmissionRequestReceived != total) return;

        ReadOnlySpan<byte> body = buffer.AsSpan(0, total);
        if (!AdmissionCodec.TryReadRequestHeader(body, out AdmissionRequestHeader header) ||
            !AdmissionCodec.TryValidateRecords(body[AdmissionCodec.RequestHeaderBytes..], header.RecordCount))
        {
            RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
            return;
        }
        AdmissionDecision decision = _admissionState!.EvaluateServer(in header,
            body[AdmissionCodec.RequestHeaderBytes..], _protocolSchemaHash);
        ReleaseAdmissionBuffer(peer);
        CompleteAdmission(peer, in decision);
    }

    private void SendAdmissionRequest(LiteNetLibPeer peer)
    {
        if (!_admissionConfigured || _admissionIsServer || _admissionState is null) return;
        byte[] body = ArrayPool<byte>.Shared.Rent(AdmissionCodec.MaxRequestBytes);
        try
        {
            int length = _admissionState.WriteClientRequest(body, _protocolSchemaHash);
            if (length <= 0)
            {
                RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
                return;
            }
            for (int offset = 0; offset < length;)
            {
                int dataLength = Math.Min(AdmissionCodec.MaxChunkDataBytes, length - offset);
                var writer = _systemWriter.Writer;
                int frameLength = LiteNetLibAdmissionWire.FrameHeaderBytes + AdmissionCodec.ChunkHeaderBytes + dataLength;
                writer.SetPosition(frameLength);
                var frame = writer.Data.AsSpan(0, frameLength);
                frame[0] = LiteNetLibAdmissionWire.FrameType;
                frame[1] = LiteNetLibAdmissionWire.RequestChunkKind;
                if (!AdmissionCodec.TryWriteRequestChunk(frame[LiteNetLibAdmissionWire.FrameHeaderBytes..], length, offset,
                        body.AsSpan(offset, dataLength), out _))
                {
                    writer.SetPosition(0);
                    RejectPeer(peer, new AdmissionDecision(AdmissionReason.InvalidExchange, default));
                    return;
                }
                peer.RawPeer.Send(writer, 0, WireDelivery.ReliableOrdered);
                offset += dataLength;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(body);
        }
    }

    private void SendAdmissionDecision(LiteNetLibPeer peer, in AdmissionDecision decision)
    {
        var writer = _systemWriter.Writer;
        int maxFrame = LiteNetLibAdmissionWire.FrameHeaderBytes + AdmissionCodec.MaxDecisionBytes;
        writer.SetPosition(maxFrame);
        var frame = writer.Data.AsSpan(0, maxFrame);
        frame[0] = LiteNetLibAdmissionWire.FrameType;
        frame[1] = LiteNetLibAdmissionWire.DecisionKind;
        if (!AdmissionCodec.TryWriteDecision(frame[LiteNetLibAdmissionWire.FrameHeaderBytes..], in decision, out int written))
        {
            writer.SetPosition(0);
            return;
        }
        writer.SetPosition(LiteNetLibAdmissionWire.FrameHeaderBytes + written);
        peer.RawPeer.Send(writer, 0, WireDelivery.ReliableOrdered);
    }

    private static void DisconnectWithDecision(LiteNetLibPeer peer, in AdmissionDecision decision)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(AdmissionCodec.MaxDecisionBytes);
        try
        {
            // The library copies the payload synchronously, so the pooled buffer is safe to return here.
            if (AdmissionCodec.TryWriteDecision(buffer, in decision, out int written))
                peer.RawPeer.Disconnect(buffer, 0, written);
            else
                peer.RawPeer.Disconnect();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Stop();
        _listener.NetworkReceiveEvent -= OnNetworkReceive;
        _listener.PeerConnectedEvent -= OnPeerConnected;
        _listener.PeerDisconnectedEvent -= OnPeerDisconnected;
        _listener.ConnectionRequestEvent -= OnConnectionRequest;
        _listener.ClearNetworkReceiveEvent();
        _listener.ClearNetworkReceiveUnconnectedEvent();

        NetworkReceiveEvent = null;
        PeerConnectedEvent = null;
        PeerDisconnectedEvent = null;
        ConnectionRequestEvent = null;
        RevisionControlReceived = null;
        PeerAdmittedEvent = null;
        PeerAdmissionRejectedEvent = null;
    }
}
