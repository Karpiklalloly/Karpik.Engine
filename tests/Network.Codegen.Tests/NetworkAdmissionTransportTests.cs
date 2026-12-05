using System.Buffers.Binary;
using System.Text;
using Karpik.Engine.Shared.Network.Core;
using Karpik.Engine.Shared.Network.LiteNetLib;
using LiteNetLib;
using LiteNetLib.Utils;
using Xunit;
using DeliveryMethod = Karpik.Engine.Shared.Network.Core.DeliveryMethod;
using WireDelivery = LiteNetLib.DeliveryMethod;

namespace Network.Codegen.Tests;

/// <summary>
/// Transport-level admission coverage over real LiteNetLib loopback: one bounded exchange, the per-peer
/// gameplay gate, legacy peers without the marker and the refusal paths.
/// </summary>
public sealed class NetworkAdmissionTransportTests
{
    private static readonly byte[] IdentityA = NetworkAdmissionTestHarness.Identity(0x11);

    [Theory]
    [InlineData(null, AdmissionReason.Accepted)]
    [InlineData(0L, AdmissionReason.Accepted)]
    [InlineData(NetworkAdmissionTestHarness.WireHash, AdmissionReason.WireSchemaMismatch)]
    public void Real_startup_systems_negotiate_even_without_modding(long? clientWireHash, AdmissionReason expected)
    {
        using var server = new LiteNetLibNetworkManager();
        using var client = new LiteNetLibNetworkManager();
        var schema = new TestSchema();
        var config = new NetworkConfig { Address = "127.0.0.1", Port = server.GetFreePort(), Key = NetworkAdmissionTestHarness.Key };
        NetworkAdmissionState? clientState = null;
        if (clientWireHash is { } wire)
        {
            clientState = new NetworkAdmissionState();
            clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(wire));
        }
        server.ConnectionRequestEvent += request => request.AcceptIfKey(config.Key);
        int serverAdmitted = 0;
        AdmissionReason? clientDecision = null;
        server.PeerAdmittedEvent += _ => serverAdmitted++;
        client.PeerAdmittedEvent += _ => clientDecision = AdmissionReason.Accepted;
        client.PeerAdmissionRejectedEvent += (_, reason, _) => clientDecision = reason;

        new global::Network.Server.LiteNetLib.Systems.InitNetworkClientSystem(server, schema, config).Init();
        new Karpik.Engine.Client.Network.LiteNetLib.Systems.InitNetworkClientSystem(client, schema, config, clientState).Init();

        Assert.True(server.AdmissionArmed);
        Assert.True(client.AdmissionArmed);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.PollEvents(); }, () => clientDecision.HasValue);
        Assert.Equal(expected, clientDecision);
        Assert.Equal(expected == AdmissionReason.Accepted ? 1 : 0, serverAdmitted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Legacy_disconnect_callback_can_read_additional_data(bool armAdmission)
    {
        using var server = new LiteNetLibNetworkManager();
        server.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
        if (armAdmission)
        {
            var state = new NetworkAdmissionState();
            state.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
            Assert.True(server.TryConfigureAdmission(state, isServer: true, NetworkAdmissionTestHarness.ExchangeTimeout));
        }
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        int port = server.GetFreePort();
        server.Start(port);
        byte[]? received = null;
        server.PeerDisconnectedEvent += (_, info) =>
        {
            var data = Assert.IsType<LiteNetLibDisconnectInfo>(info).Info.AdditionalData;
            received = data.GetRemainingBytesSpan().ToArray();
        };
        using var client = new RawAdmissionClient(manualHandshake: true, admissionMarker: false);
        client.Connect(port, NetworkAdmissionTestHarness.Key);
        void Pump() { server.PollEvents(); client.Poll(); }
        NetworkAdmissionTestHarness.PumpUntil(Pump, () => client.Frames.Count > 0 && server.FirstPeer is not null);
        byte[] payload = [10, 20, 30];
        client.Peer!.Disconnect(payload);
        NetworkAdmissionTestHarness.PumpUntil(Pump, () => received is not null);
        Assert.Equal(payload, received);
    }

    private sealed class TestSchema : INetworkProtocolSchema
    {
        public long ProtocolSchemaHash => NetworkAdmissionTestHarness.SchemaHash;
    }

    [Fact]
    public void Accepted_exchange_admits_each_side_once_before_any_gameplay()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(true, RequireMatchingR);
        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(
            NetworkAdmissionTestHarness.WireHash, ("R", "1.0.0", IdentityA)));
        using var pair = new AdmissionPair(serverState, clientState);

        var serverEvents = new List<string>();
        var clientEvents = new List<string>();
        var values = new List<int>();
        bool serverAdmitted = false;
        bool clientAdmitted = false;
        int rejected = 0;
        pair.Server.PeerConnectedEvent += _ => serverEvents.Add("connected");
        pair.Server.PeerAdmittedEvent += _ =>
        {
            serverAdmitted = true;
            serverEvents.Add("admitted");
        };
        pair.Server.PeerAdmissionRejectedEvent += (_, _, _) => rejected++;
        pair.Client.PeerConnectedEvent += _ => clientEvents.Add("connected");
        pair.Client.PeerAdmittedEvent += _ =>
        {
            clientAdmitted = true;
            clientEvents.Add("admitted");
        };
        pair.Client.PeerAdmissionRejectedEvent += (_, _, _) => rejected++;
        pair.Server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            Assert.True(serverAdmitted);
            values.Add(NetworkAdmissionTestHarness.ReadValue(reader));
            reader.Recycle();
        };
        pair.Client.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            Assert.True(clientAdmitted);
            values.Add(NetworkAdmissionTestHarness.ReadValue(reader));
            reader.Recycle();
        };

        pair.PumpUntil(() => serverAdmitted && clientAdmitted);

        Assert.Equal(["connected", "admitted"], serverEvents);
        Assert.Equal(["connected", "admitted"], clientEvents);
        Assert.Equal(0, rejected);
        Assert.Empty(values);
        Assert.NotNull(pair.Server.FirstPeer);
        Assert.NotNull(pair.Client.FirstPeer);

        Send(pair.Server, pair.Server.FirstPeer!, 7);
        pair.PumpUntil(() => values.Count == 1);
        Assert.Equal([7], values);
        Send(pair.Client, pair.Client.FirstPeer!, 8);
        pair.PumpUntil(() => values.Count == 2);
        Assert.Equal([7, 8], values);
    }

    [Fact]
    public void Missing_required_mod_rejects_before_disconnect_without_admission()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(true, RequireMissingR);
        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(
            NetworkAdmissionTestHarness.WireHash, ("C", "1.0.0", IdentityA)));
        using var pair = new AdmissionPair(serverState, clientState);

        var clientEvents = new List<string>();
        var clientReason = AdmissionReason.Accepted;
        string? clientModId = null;
        var serverReason = AdmissionReason.Accepted;
        string? serverModId = null;
        int admitted = 0;
        int payloads = 0;
        pair.Client.PeerAdmissionRejectedEvent += (_, reason, modId) =>
        {
            clientReason = reason;
            clientModId = modId;
            clientEvents.Add("rejected");
        };
        pair.Client.PeerDisconnectedEvent += (_, _) => clientEvents.Add("disconnected");
        pair.Client.PeerAdmittedEvent += _ => admitted++;
        pair.Server.PeerAdmissionRejectedEvent += (_, reason, modId) =>
        {
            serverReason = reason;
            serverModId = modId;
        };
        pair.Server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        pair.Client.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };

        pair.PumpUntil(() => clientEvents.Contains("disconnected"));

        Assert.Equal(["rejected", "disconnected"], clientEvents);
        Assert.Equal(AdmissionReason.MissingRequiredMod, clientReason);
        Assert.Equal("R", clientModId);
        Assert.Equal(AdmissionReason.MissingRequiredMod, serverReason);
        Assert.Equal("R", serverModId);
        Assert.Equal(0, admitted);
        Assert.Equal(0, payloads);
        Assert.Null(pair.Client.FirstPeer);
    }

    [Fact]
    public void A_foreign_protocol_schema_never_connects_or_delivers_while_admission_is_armed()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(NetworkAdmissionTestHarness.WireHash));

        using var server = new LiteNetLibNetworkManager();
        using var client = new LiteNetLibNetworkManager();
        server.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
        client.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash + 1);
        Assert.True(server.TryConfigureAdmission(serverState, isServer: true, NetworkAdmissionTestHarness.ExchangeTimeout));
        Assert.True(client.TryConfigureAdmission(clientState, isServer: false, NetworkAdmissionTestHarness.ExchangeTimeout));
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        int connected = 0;
        int admitted = 0;
        int rejected = 0;
        int payloads = 0;
        int disconnected = 0;
        server.PeerConnectedEvent += _ => connected++;
        server.PeerAdmittedEvent += _ => admitted++;
        server.PeerAdmissionRejectedEvent += (_, _, _) => rejected++;
        server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        server.PeerDisconnectedEvent += (_, _) => disconnected++;
        client.PeerConnectedEvent += _ => connected++;
        client.PeerAdmittedEvent += _ => admitted++;
        client.PeerAdmissionRejectedEvent += (_, _, _) => rejected++;
        client.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        client.PeerDisconnectedEvent += (_, _) => disconnected++;

        var port = server.GetFreePort();
        server.Start(port);
        client.Start(0);
        client.Connect("127.0.0.1", port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.PollEvents(); }, () => disconnected != 0);

        Assert.Equal(0, connected);
        Assert.Equal(0, admitted);
        Assert.Equal(0, rejected);
        Assert.Equal(0, payloads);
    }

    [Fact]
    public void A_marker_less_peer_is_admitted_without_frames_and_keeps_legacy_bytes()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        using var server = StartArmedServer(serverState, out int port);
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);

        long polls = 0;
        long connectedAt = -1;
        long admittedAt = -1;
        IPeer? admitted = null;
        var events = new List<string>();
        server.PeerConnectedEvent += _ =>
        {
            events.Add("connected");
            connectedAt = polls;
        };
        server.PeerAdmittedEvent += peer =>
        {
            Assert.Contains("connected", events);
            events.Add("admitted");
            admittedAt = polls;
            admitted = peer;
            var writer = server.CreateWriter();
            NetworkAdmissionTestHarness.WriteValue(writer, 0x11223344);
            server.SendToAll(writer, DeliveryMethod.ReliableOrdered);
        };
        using var client = new RawAdmissionClient(manualHandshake: true, admissionMarker: false);

        client.Connect(port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() =>
        {
            server.PollEvents();
            client.Poll();
            polls++;
        }, () => client.Frames.Count >= 2);

        Assert.Equal(["connected", "admitted"], events);
        Assert.Equal(connectedAt, admittedAt);
        Assert.NotNull(admitted);
        Assert.Same(admitted, server.FirstPeer);
        Assert.Equal(2, client.Frames.Count);
        Assert.Equal(
            new byte[] { (byte)PacketType.Handshake, 0x43, 0x05, 0, 0, 0, 0, 0, 0 },
            client.Frames[0]);
        Assert.Equal(new byte[] { (byte)PacketType.Command, 0x44, 0x33, 0x22, 0x11 }, client.Frames[1]);
    }

    [Fact]
    public void A_connection_request_without_the_marker_is_rejected_when_mods_are_required()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(true, RequireMissingR);
        using var server = StartArmedServer(serverState, out int port);
        bool? supportsAdmission = null;
        IPeer? accepted = null;
        int connected = 0;
        int admitted = 0;
        int payloads = 0;
        server.ConnectionRequestEvent += request =>
        {
            supportsAdmission = request.SupportsAdmission;
            accepted = request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        };
        server.PeerConnectedEvent += _ => connected++;
        server.PeerAdmittedEvent += _ => admitted++;
        server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        using var client = new RawAdmissionClient(manualHandshake: false, admissionMarker: false);

        client.Connect(port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.Poll(); },
            () => client.LastDisconnectReason is not null);

        Assert.False(supportsAdmission);
        Assert.Null(accepted);
        Assert.Equal(0, connected);
        Assert.Equal(0, admitted);
        Assert.Equal(0, payloads);
        Assert.Equal(DisconnectReason.ConnectionRejected, client.LastDisconnectReason!.Value);
    }

    [Fact]
    public void Gameplay_and_revision_control_stay_closed_until_admission()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(true, RequireMatchingR);
        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(
            NetworkAdmissionTestHarness.WireHash, ("R", "1.0.0", IdentityA)));
        using var pair = new AdmissionPair(serverState, clientState, revision: true);

        var values = new List<int>();
        bool clientAdmitted = false;
        int connectedCallbacks = 0;
        pair.Server.PeerConnectedEvent += peer =>
        {
            Assert.Null(pair.Server.FirstPeer);
            Assert.False(pair.Server.CanBeginRevisionTransition);
            Assert.False(pair.Server.TrySendRevisionControl(peer, 1, 1, NetworkAdmissionTestHarness.InitialRevision, []));
            Send(pair.Server, peer, 1);
            SendToAll(pair.Server, 2);
            connectedCallbacks++;
        };
        pair.Server.PeerAdmittedEvent += peer =>
        {
            Assert.NotNull(pair.Server.FirstPeer);
            Assert.True(pair.Server.CanBeginRevisionTransition);
            Send(pair.Server, peer, 3);
            SendToAll(pair.Server, 4);
        };
        pair.Client.PeerConnectedEvent += _ => Assert.Null(pair.Client.FirstPeer);
        pair.Client.PeerAdmittedEvent += _ => clientAdmitted = true;
        pair.Client.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            Assert.True(clientAdmitted);
            values.Add(NetworkAdmissionTestHarness.ReadValue(reader));
            reader.Recycle();
        };

        pair.PumpUntil(() => values.Count >= 2);

        Assert.Equal(1, connectedCallbacks);
        Assert.Equal([3, 4], values);
    }

    [Fact]
    public void A_silent_capable_peer_times_out_into_a_rejection()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        using var server = StartArmedServer(serverState, out int port, TimeSpan.FromMilliseconds(250));
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        var rejected = AdmissionReason.Accepted;
        int connected = 0;
        int admitted = 0;
        int payloads = 0;
        int disconnected = 0;
        server.PeerConnectedEvent += _ => connected++;
        server.PeerAdmittedEvent += _ => admitted++;
        server.PeerAdmissionRejectedEvent += (_, reason, _) => rejected = reason;
        server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        server.PeerDisconnectedEvent += (_, _) => disconnected++;
        using var client = new RawAdmissionClient(manualHandshake: true, admissionMarker: true);

        client.Connect(port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.Poll(); }, () => disconnected != 0);

        Assert.Equal(1, connected);
        Assert.Equal(0, admitted);
        Assert.Equal(0, payloads);
        Assert.Equal(AdmissionReason.InvalidExchange, rejected);
    }

    public enum MalformedExchange
    {
        GameplayFirstFrame,
        ChunkOffsetGap,
        OversizedTotal,
        DuplicateRecordId,
        TrailingBytes,
        RecordCountOverflow,
    }

    [Theory]
    [InlineData(MalformedExchange.GameplayFirstFrame)]
    [InlineData(MalformedExchange.ChunkOffsetGap)]
    [InlineData(MalformedExchange.OversizedTotal)]
    [InlineData(MalformedExchange.DuplicateRecordId)]
    [InlineData(MalformedExchange.TrailingBytes)]
    [InlineData(MalformedExchange.RecordCountOverflow)]
    public void Malformed_exchange_is_rejected_without_admission(MalformedExchange exchange)
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        using var server = StartArmedServer(serverState, out int port);
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        var rejected = AdmissionReason.Accepted;
        string? modId = "sentinel";
        int connected = 0;
        int admitted = 0;
        int payloads = 0;
        server.PeerConnectedEvent += _ => connected++;
        server.PeerAdmittedEvent += _ => admitted++;
        server.PeerAdmissionRejectedEvent += (_, reason, id) =>
        {
            rejected = reason;
            modId = id;
        };
        server.NetworkReceiveEvent += (_, reader, _, _) =>
        {
            payloads++;
            reader.Recycle();
        };
        using var client = new RawAdmissionClient(manualHandshake: true, admissionMarker: true);

        client.Connect(port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.Poll(); }, () => connected != 0);
        foreach (byte[] frame in MalformedExchangeFrames(exchange)) client.Send(frame);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); client.Poll(); },
            () => client.LastDisconnectReason is not null);

        Assert.Equal(AdmissionReason.InvalidExchange, rejected);
        Assert.Null(modId);
        Assert.Equal(0, admitted);
        Assert.Equal(0, payloads);
        Assert.Null(server.FirstPeer);
    }

    [Fact]
    public void A_rejected_exchange_leaves_no_state_for_the_next_capable_client()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        using var server = StartArmedServer(serverState, out int port);
        server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
        int connected = 0;
        int admitted = 0;
        server.PeerConnectedEvent += _ => connected++;
        server.PeerAdmittedEvent += _ => admitted++;

        using (var malformed = new RawAdmissionClient(manualHandshake: true, admissionMarker: true))
        {
            malformed.Connect(port, NetworkAdmissionTestHarness.Key);
            NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); malformed.Poll(); }, () => connected != 0);
            foreach (byte[] frame in MalformedExchangeFrames(MalformedExchange.DuplicateRecordId)) malformed.Send(frame);
            NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); malformed.Poll(); },
                () => malformed.LastDisconnectReason is not null);
        }

        Assert.Equal(0, admitted);
        Assert.Null(server.FirstPeer);

        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(NetworkAdmissionTestHarness.WireHash));
        using var capable = new LiteNetLibNetworkManager();
        capable.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
        Assert.True(capable.TryConfigureAdmission(clientState, isServer: false, NetworkAdmissionTestHarness.ExchangeTimeout));
        capable.Start(0);
        capable.Connect("127.0.0.1", port, NetworkAdmissionTestHarness.Key);
        NetworkAdmissionTestHarness.PumpUntil(() => { server.PollEvents(); capable.PollEvents(); },
            () => admitted != 0 && capable.FirstPeer is not null);

        Assert.Equal(1, admitted);
        Assert.NotNull(server.FirstPeer);
        Assert.NotNull(capable.FirstPeer);
    }

    [Fact]
    public void An_admitted_idle_connection_allocates_nothing_across_a_thousand_polls()
    {
        var serverState = new NetworkAdmissionState();
        serverState.PublishServer(false, NetworkAdmissionTestHarness.AcceptAll);
        var clientState = new NetworkAdmissionState();
        clientState.PublishClient(NetworkAdmissionTestHarness.BuildRequest(
            NetworkAdmissionTestHarness.WireHash, ("R", "1.0.0", IdentityA)));
        using var pair = new AdmissionPair(serverState, clientState);
        bool serverAdmitted = false;
        bool clientAdmitted = false;
        pair.Server.PeerAdmittedEvent += _ => serverAdmitted = true;
        pair.Client.PeerAdmittedEvent += _ => clientAdmitted = true;
        pair.PumpUntil(() => serverAdmitted && clientAdmitted);

        // Warm pump: JIT, pooled events and the first keepalive phase are outside the measurement.
        for (int i = 0; i < 100; i++) pair.Pump();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) pair.Pump();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    private static LiteNetLibNetworkManager StartArmedServer(NetworkAdmissionState state, out int port,
        TimeSpan? timeout = null, bool revision = false)
    {
        var server = new LiteNetLibNetworkManager();
        server.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
        if (revision) server.ConfigureRevisionTransitions(NetworkAdmissionTestHarness.InitialRevision);
        Assert.True(server.TryConfigureAdmission(state, isServer: true,
            timeout ?? NetworkAdmissionTestHarness.ExchangeTimeout));
        port = server.GetFreePort();
        server.Start(port);
        return server;
    }

    private static void Send(LiteNetLibNetworkManager manager, IPeer peer, int value)
    {
        var writer = manager.CreateWriter();
        NetworkAdmissionTestHarness.WriteValue(writer, value);
        peer.Send(writer, DeliveryMethod.ReliableOrdered);
    }

    private static void SendToAll(LiteNetLibNetworkManager manager, int value)
    {
        var writer = manager.CreateWriter();
        NetworkAdmissionTestHarness.WriteValue(writer, value);
        manager.SendToAll(writer, DeliveryMethod.ReliableOrdered);
    }

    /// <summary>Stand-in for LuaModAdmissionPolicy: the request must name R with the published version and identity.</summary>
    private static AdmissionDecision RequireMatchingR(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        Assert.Equal(NetworkAdmissionTestHarness.SchemaHash, protocolSchemaHash);
        Assert.Equal(NetworkAdmissionTestHarness.SchemaHash, header.ProtocolSchemaHash);
        Assert.Equal(NetworkAdmissionTestHarness.WireHash, header.WireSchemaHash);
        Assert.Equal(1, header.RecordCount);
        Assert.True(AdmissionCodec.TryReadRecord(ref records, out ReadOnlySpan<byte> id, out ReadOnlySpan<byte> version,
            out ReadOnlySpan<byte> identity));
        Assert.True(records.IsEmpty);
        Assert.Equal("R", Encoding.UTF8.GetString(id));
        Assert.Equal("1.0.0", Encoding.UTF8.GetString(version));
        Assert.True(identity.SequenceEqual(IdentityA));
        return new AdmissionDecision(AdmissionReason.Accepted, default);
    }

    /// <summary>Stand-in for LuaModAdmissionPolicy: the required mod R is absent from this request.</summary>
    private static AdmissionDecision RequireMissingR(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        Assert.Equal(NetworkAdmissionTestHarness.SchemaHash, protocolSchemaHash);
        Assert.True(AdmissionCodec.TryReadRecord(ref records, out ReadOnlySpan<byte> id, out _, out _));
        Assert.NotEqual("R", Encoding.UTF8.GetString(id));
        return new AdmissionDecision(AdmissionReason.MissingRequiredMod, "R"u8);
    }

    private static IReadOnlyList<byte[]> MalformedExchangeFrames(MalformedExchange exchange)
    {
        switch (exchange)
        {
            case MalformedExchange.GameplayFirstFrame:
                return [new byte[] { (byte)PacketType.Command, 1, 2, 3 }];
            case MalformedExchange.ChunkOffsetGap:
            {
                const int total = 2000;
                byte[] first = new byte[AdmissionCodec.ChunkHeaderBytes + AdmissionCodec.MaxChunkDataBytes];
                Assert.True(AdmissionCodec.TryWriteRequestChunk(first, total, 0,
                    new byte[AdmissionCodec.MaxChunkDataBytes], out _));
                byte[] second = new byte[AdmissionCodec.ChunkHeaderBytes + AdmissionCodec.MaxChunkDataBytes];
                Assert.True(AdmissionCodec.TryWriteRequestChunk(second, total, 1000,
                    new byte[AdmissionCodec.MaxChunkDataBytes], out _));
                return
                [
                    AdmissionFrame(LiteNetLibAdmissionWire.RequestChunkKind, first),
                    AdmissionFrame(LiteNetLibAdmissionWire.RequestChunkKind, second),
                ];
            }
            case MalformedExchange.OversizedTotal:
            {
                byte[] payload = new byte[AdmissionCodec.ChunkHeaderBytes + sizeof(int)];
                BinaryPrimitives.WriteInt32LittleEndian(payload, AdmissionCodec.MaxRequestBytes + 1);
                return [AdmissionFrame(LiteNetLibAdmissionWire.RequestChunkKind, payload)];
            }
            case MalformedExchange.DuplicateRecordId:
                return ChunkRequest(BuildBody(2, NetworkAdmissionTestHarness.BuildRecords(
                    ("R", "1.0.0", IdentityA), ("R", "1.0.0", IdentityA)), 0));
            case MalformedExchange.TrailingBytes:
                return ChunkRequest(BuildBody(1,
                    NetworkAdmissionTestHarness.BuildRecords(("R", "1.0.0", IdentityA)), 1));
            case MalformedExchange.RecordCountOverflow:
                return ChunkRequest(BuildBody(AdmissionCodec.MaxRecords + 1,
                    NetworkAdmissionTestHarness.BuildRecords(("R", "1.0.0", IdentityA)), 0));
            default:
                throw new ArgumentOutOfRangeException(nameof(exchange), exchange, null);
        }
    }

    private static byte[] BuildBody(int recordCount, ReadOnlySpan<byte> records, int trailingBytes)
    {
        byte[] body = new byte[AdmissionCodec.RequestHeaderBytes + records.Length + trailingBytes];
        Assert.True(AdmissionCodec.TryWriteRequestHeader(body, NetworkAdmissionTestHarness.Header(recordCount,
            NetworkAdmissionTestHarness.SchemaHash, NetworkAdmissionTestHarness.WireHash)));
        records.CopyTo(body.AsSpan(AdmissionCodec.RequestHeaderBytes));
        return body;
    }

    private static IReadOnlyList<byte[]> ChunkRequest(byte[] body)
    {
        var frames = new List<byte[]>();
        for (int offset = 0; offset < body.Length;)
        {
            int length = Math.Min(AdmissionCodec.MaxChunkDataBytes, body.Length - offset);
            byte[] payload = new byte[AdmissionCodec.ChunkHeaderBytes + length];
            Assert.True(AdmissionCodec.TryWriteRequestChunk(payload, body.Length, offset,
                body.AsSpan(offset, length), out _));
            frames.Add(AdmissionFrame(LiteNetLibAdmissionWire.RequestChunkKind, payload));
            offset += length;
        }
        return frames;
    }

    private static byte[] AdmissionFrame(byte kind, ReadOnlySpan<byte> payload)
    {
        byte[] frame = new byte[LiteNetLibAdmissionWire.FrameHeaderBytes + payload.Length];
        frame[0] = LiteNetLibAdmissionWire.FrameType;
        frame[1] = kind;
        payload.CopyTo(frame.AsSpan(LiteNetLibAdmissionWire.FrameHeaderBytes));
        return frame;
    }

    private sealed class AdmissionPair : IDisposable
    {
        public readonly LiteNetLibNetworkManager Server;
        public readonly LiteNetLibNetworkManager Client;
        public int Port { get; }

        public AdmissionPair(NetworkAdmissionState serverState, NetworkAdmissionState clientState, bool revision = false)
        {
            Server = new LiteNetLibNetworkManager();
            Client = new LiteNetLibNetworkManager();
            Server.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
            Client.ConfigureProtocolSchema(NetworkAdmissionTestHarness.SchemaHash);
            if (revision)
            {
                Server.ConfigureRevisionTransitions(NetworkAdmissionTestHarness.InitialRevision);
                Client.ConfigureRevisionTransitions(NetworkAdmissionTestHarness.InitialRevision);
            }
            Assert.True(Server.TryConfigureAdmission(serverState, isServer: true, NetworkAdmissionTestHarness.ExchangeTimeout));
            Assert.True(Client.TryConfigureAdmission(clientState, isServer: false, NetworkAdmissionTestHarness.ExchangeTimeout));
            Server.ConnectionRequestEvent += request => request.AcceptIfKey(NetworkAdmissionTestHarness.Key);
            Port = Server.GetFreePort();
            Server.Start(Port);
            Client.Start(0);
            Client.Connect("127.0.0.1", Port, NetworkAdmissionTestHarness.Key);
        }

        public void Pump()
        {
            Server.PollEvents();
            Client.PollEvents();
        }

        public void PumpUntil(Func<bool> condition) => NetworkAdmissionTestHarness.PumpUntil(Pump, condition);

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }

    /// <summary>A plain LiteNetLib peer: it never speaks the admission protocol unless a test says so.</summary>
    private sealed class RawAdmissionClient : IDisposable
    {
        private readonly NetManager _client;
        private readonly bool _manualHandshake;
        private readonly bool _admissionMarker;
        public readonly List<byte[]> Frames = new();
        public DisconnectReason? LastDisconnectReason;
        public NetPeer? Peer;

        public RawAdmissionClient(bool manualHandshake, bool admissionMarker)
        {
            _manualHandshake = manualHandshake;
            _admissionMarker = admissionMarker;
            var listener = new EventBasedNetListener();
            listener.PeerConnectedEvent += peer =>
            {
                Peer = peer;
                if (!_manualHandshake) return;
                var handshake = new NetDataWriter();
                handshake.Put((byte)PacketType.Handshake);
                handshake.Put(NetworkAdmissionTestHarness.SchemaHash);
                peer.Send(handshake, WireDelivery.ReliableOrdered);
            };
            listener.PeerDisconnectedEvent += (_, info) => LastDisconnectReason = info.Reason;
            listener.NetworkReceiveEvent += (_, reader, _, _) =>
            {
                Frames.Add(reader.GetRemainingBytesSpan().ToArray());
                reader.Recycle();
            };
            _client = new NetManager(listener);
            Assert.True(_client.Start());
        }

        public void Connect(int port, string key)
        {
            if (!_admissionMarker)
            {
                _client.Connect("127.0.0.1", port, key);
                return;
            }
            var data = new NetDataWriter();
            data.Put(key);
            data.Put(Encoding.ASCII.GetBytes(LiteNetLibNetworkManager.AdmissionCapabilityMarker));
            _client.Connect("127.0.0.1", port, data);
        }

        public void Send(byte[] frame) => Peer!.Send(frame, WireDelivery.ReliableOrdered);

        public void Poll() => _client.PollEvents();

        public void Dispose() => _client.Stop();
    }
}
