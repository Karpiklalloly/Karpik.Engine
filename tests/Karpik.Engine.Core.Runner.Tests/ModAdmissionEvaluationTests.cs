using System.Text;
using Karpik.Engine.Shared.Modding.Lua;
using Karpik.Engine.Shared.Network.Core;
using Xunit;

/// <summary>AC-6..AC-11: the pure server comparison over decoded admission requests.</summary>
public sealed class ModAdmissionEvaluationTests
{
    private const long ProtocolHash = 0x0123_4567_89AB_CDEF;

    [Fact]
    public void Extra_client_entries_are_ignored_when_every_required_mod_matches()
    {
        var state = ServerState([Requirement("R", "1.0.0", Identity(1))], wireHash: 0, compareIdentity: true);
        var request = CreateRequest(wireHash: 0,
            Rec("C", "9.9.9"),
            Rec("R", "1.0.0", Identity(1)));

        Assert.Equal(AdmissionReason.Accepted, Decide(state, request).Reason);
    }

    [Fact]
    public void Missing_required_mod_reports_the_mod_id()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: true);
        var request = CreateRequest(wireHash: 0, Rec("C", "1.0.0"));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.MissingRequiredMod, decision.Reason);
        Assert.Equal("R", ModId(decision));
    }

    [Fact]
    public void Debug_server_rejects_a_changed_projection_identity_while_release_accepts_the_version()
    {
        var requirement = Requirement("R", "1.0.0", Identity(1));
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.0", Identity(2)));

        var debug = Decide(ServerState([requirement], wireHash: 0, compareIdentity: true), request);
        Assert.Equal(AdmissionReason.DebugHashMismatch, debug.Reason);
        Assert.Equal("R", ModId(debug));

        var release = Decide(ServerState([requirement], wireHash: 0, compareIdentity: false), request);
        Assert.Equal(AdmissionReason.Accepted, release.Reason);
    }

    [Fact]
    public void Debug_server_does_not_fall_back_when_the_identity_is_absent()
    {
        var state = ServerState([Requirement("R", "1.0.0", Identity(1))], wireHash: 0, compareIdentity: true);
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.0"));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.DebugHashMismatch, decision.Reason);
        Assert.Equal("R", ModId(decision));
    }

    [Fact]
    public void Debug_server_compares_only_the_identity_not_the_declared_version()
    {
        var state = ServerState([Requirement("R", "1.0.0", Identity(1))], wireHash: 0, compareIdentity: true);
        var request = CreateRequest(wireHash: 0, Rec("R", "9.9.9", Identity(1)));

        Assert.Equal(AdmissionReason.Accepted, Decide(state, request).Reason);
    }

    [Fact]
    public void Release_server_reports_a_version_mismatch_with_the_mod_id()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: false);
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.1"));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.ReleaseVersionMismatch, decision.Reason);
        Assert.Equal("R", ModId(decision));
    }

    [Fact]
    public void Release_server_does_not_use_the_identity_when_the_version_differs()
    {
        var state = ServerState([Requirement("R", "1.0.0", Identity(1))], wireHash: 0, compareIdentity: false);
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.1", Identity(1)));

        Assert.Equal(AdmissionReason.ReleaseVersionMismatch, Decide(state, request).Reason);
    }

    [Fact]
    public void Wire_zero_on_the_client_against_a_nonzero_server_is_a_wire_mismatch()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 42, compareIdentity: false);
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.0"));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.WireSchemaMismatch, decision.Reason);
        Assert.Null(ModId(decision));
    }

    [Fact]
    public void Wire_nonzero_on_the_client_against_a_zero_server_is_a_wire_mismatch()
    {
        var state = ServerState([Requirement("R", "1.0.0", Identity(1))], wireHash: 0, compareIdentity: true);
        var request = CreateRequest(wireHash: 42, Rec("R", "1.0.0", Identity(1)));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.WireSchemaMismatch, decision.Reason);
        Assert.Null(ModId(decision));
    }

    [Fact]
    public void Unsupported_exchange_revision_is_base_incompatible_before_missing_mods()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: false);
        var request = CreateRequest(wireHash: 0, revision: (ushort)(AdmissionCodec.ExchangeRevision + 1));

        var decision = Decide(state, request);

        Assert.Equal(AdmissionReason.BaseIncompatible, decision.Reason);
        Assert.Null(ModId(decision));
    }

    [Fact]
    public void Foreign_protocol_schema_hash_is_base_incompatible()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: false);
        var request = CreateRequest(wireHash: 0, Rec("R", "1.0.0"));

        var decision = Decide(state, request, ProtocolHash + 1);

        Assert.Equal(AdmissionReason.BaseIncompatible, decision.Reason);
        Assert.Null(ModId(decision));
    }

    [Fact]
    public void Malformed_records_are_an_invalid_exchange()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: false);
        var header = new AdmissionRequestHeader(AdmissionCodec.ExchangeRevision, 1, ProtocolHash, 0);

        var decision = state.EvaluateServer(in header, [0xFF], ProtocolHash);

        Assert.Equal(AdmissionReason.InvalidExchange, decision.Reason);
    }

    [Fact]
    public void A_record_count_that_does_not_match_the_body_is_an_invalid_exchange()
    {
        var state = ServerState([Requirement("R", "1.0.0")], wireHash: 0, compareIdentity: false);
        var valid = CreateRequest(wireHash: 0, Rec("R", "1.0.0"), Rec("C", "1.0.0"));
        var header = valid.Header with { RecordCount = 1 };

        var decision = state.EvaluateServer(in header, valid.Records, ProtocolHash);

        Assert.Equal(AdmissionReason.InvalidExchange, decision.Reason);
    }

    [Fact]
    public void Evaluating_before_the_server_input_is_published_is_an_invalid_exchange()
    {
        var state = new NetworkAdmissionState();
        var header = new AdmissionRequestHeader(AdmissionCodec.ExchangeRevision, 0, ProtocolHash, 0);

        Assert.Equal(AdmissionReason.InvalidExchange, state.EvaluateServer(in header, [], ProtocolHash).Reason);
    }

    [Fact]
    public void Shuffled_records_preserve_rejection_order_without_allocations()
    {
        var state = ServerState([Requirement("A", "1"), Requirement("Ё🌦", "1")], wireHash: 0, compareIdentity: false);
        var missing = CreateRequest(42, Rec("A", "2"));
        var wrongWire = CreateRequest(42, Rec("Ё🌦", "2"), Rec("A", "2"));
        var wrongVersion = CreateRequest(0, Rec("Ё🌦", "2"), Rec("A", "2"));
        var valid = CreateRequest(0, Rec("Ё🌦", "1"), Rec("cosmetic", "0"), Rec("A", "1"));

        Assert.Equal(AdmissionReason.MissingRequiredMod, Decide(state, missing).Reason);
        Assert.Equal("Ё🌦", ModId(Decide(state, missing)));
        Assert.Equal(AdmissionReason.WireSchemaMismatch, Decide(state, wrongWire).Reason);
        Assert.Equal(AdmissionReason.ReleaseVersionMismatch, Decide(state, wrongVersion).Reason);
        Assert.Equal("A", ModId(Decide(state, wrongVersion)));
        Assert.Equal(AdmissionReason.Accepted, Decide(state, valid).Reason);

        var reason = AdmissionReason.Accepted;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) reason |= Decide(state, valid).Reason;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(AdmissionReason.Accepted, reason);
        Assert.Equal(0L, allocated);
    }

    private static NetworkAdmissionState ServerState(LuaAdmissionInput.Requirement[] requirements, long wireHash,
        bool compareIdentity)
    {
        var state = new NetworkAdmissionState();
        LuaAdmissionInput.ForServer(requirements, wireHash, compareIdentity).Publish(state);
        return state;
    }

    private static LuaAdmissionInput.Requirement Requirement(string id, string version, byte[]? identity = null) =>
        new(Encoding.UTF8.GetBytes(id), Encoding.UTF8.GetBytes(version), identity ?? []);

    private readonly record struct Record(string Id, string Version, byte[]? Identity = null);

    private static Record Rec(string id, string version, byte[]? identity = null) =>
        new(id, version, identity);

    private static byte[] Identity(byte seed)
    {
        var identity = new byte[AdmissionCodec.ProjectionIdentityBytes];
        Array.Fill(identity, seed);
        return identity;
    }

    private readonly record struct Request(AdmissionRequestHeader Header, byte[] Records);

    private static Request CreateRequest(long wireHash, params Record[] records) =>
        CreateRequest(wireHash, AdmissionCodec.ExchangeRevision, records);

    private static Request CreateRequest(long wireHash, ushort revision, params Record[] records)
    {
        var buffer = new byte[AdmissionCodec.MaxRequestBytes];
        int offset = AdmissionCodec.RequestHeaderBytes;
        foreach (var record in records)
        {
            Assert.True(AdmissionCodec.TryWriteRecord(buffer.AsSpan(offset), Encoding.UTF8.GetBytes(record.Id),
                Encoding.UTF8.GetBytes(record.Version), record.Identity ?? [], out int written));
            offset += written;
        }
        var header = new AdmissionRequestHeader(revision, (ushort)records.Length, ProtocolHash, wireHash);
        Assert.True(AdmissionCodec.TryWriteRequestHeader(buffer, header));
        return new Request(header, buffer[AdmissionCodec.RequestHeaderBytes..offset]);
    }

    private static AdmissionDecision Decide(NetworkAdmissionState state, Request request, long? protocolHash = null)
    {
        var header = request.Header;
        return state.EvaluateServer(in header, request.Records, protocolHash ?? header.ProtocolSchemaHash);
    }

    private static string? ModId(AdmissionDecision decision)
    {
        Span<byte> buffer = stackalloc byte[AdmissionCodec.MaxModIdBytes];
        int length = decision.CopyModIdTo(buffer);
        return length == 0 ? null : Encoding.UTF8.GetString(buffer[..length]);
    }
}