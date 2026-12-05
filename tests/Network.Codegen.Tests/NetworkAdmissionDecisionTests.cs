using System.Buffers.Binary;
using System.Text;
using Karpik.Engine.Shared.Network.Core;
using Xunit;

namespace Network.Codegen.Tests;

/// <summary>
/// Decision-level coverage of the admission holder: one published server comparator is driven through
/// both verification modes, and the resulting reason and mod id are asserted.
/// </summary>
/// <remarks>
/// The comparators here are stand-ins: the shipped comparison lives in Modding (LuaModAdmissionPolicy,
/// mod-policy package). They mirror the documented decision order and decode the request, so the holder,
/// the request header and the borrowed record spans are really exercised.
/// </remarks>
public sealed class NetworkAdmissionDecisionTests
{
    private static readonly byte[] ExpectedIdentity = NetworkAdmissionTestHarness.Identity(0x11);

    [Fact]
    public void Debug_identity_mismatch_is_distinguishable_from_the_release_decision()
    {
        byte[] records = NetworkAdmissionTestHarness.BuildRecords(("R", "1.0.0", NetworkAdmissionTestHarness.Identity(0x22)));
        var header = NetworkAdmissionTestHarness.Header(1, NetworkAdmissionTestHarness.SchemaHash,
            NetworkAdmissionTestHarness.WireHash);
        var debugServer = new NetworkAdmissionState();
        debugServer.PublishServer(true, EvaluateDebugIdentity);
        var releaseServer = new NetworkAdmissionState();
        releaseServer.PublishServer(true, EvaluateReleaseVersion);

        AdmissionDecision debugDecision = debugServer.EvaluateServer(in header, records, NetworkAdmissionTestHarness.SchemaHash);
        AdmissionDecision releaseDecision = releaseServer.EvaluateServer(in header, records, NetworkAdmissionTestHarness.SchemaHash);

        Assert.Equal(AdmissionReason.DebugHashMismatch, debugDecision.Reason);
        Assert.Equal("R", ModId(in debugDecision));
        Assert.Equal(AdmissionReason.Accepted, releaseDecision.Reason);
        Assert.Equal(0, releaseDecision.ModIdLength);
    }

    [Fact]
    public void Release_version_mismatch_names_the_offending_mod()
    {
        byte[] records = NetworkAdmissionTestHarness.BuildRecords(("R", "1.0.1", ExpectedIdentity));
        var header = NetworkAdmissionTestHarness.Header(1, NetworkAdmissionTestHarness.SchemaHash,
            NetworkAdmissionTestHarness.WireHash);
        var releaseServer = new NetworkAdmissionState();
        releaseServer.PublishServer(true, EvaluateReleaseVersion);

        AdmissionDecision decision = releaseServer.EvaluateServer(in header, records, NetworkAdmissionTestHarness.SchemaHash);

        Assert.Equal(AdmissionReason.ReleaseVersionMismatch, decision.Reason);
        Assert.Equal("R", ModId(in decision));
        Assert.NotEqual(AdmissionReason.DebugHashMismatch, decision.Reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Wire_aggregate_mismatch_names_no_mod_in_either_mode(bool debug)
    {
        byte[] records = NetworkAdmissionTestHarness.BuildRecords(("R", "1.0.0", ExpectedIdentity));
        var header = NetworkAdmissionTestHarness.Header(1, NetworkAdmissionTestHarness.SchemaHash,
            NetworkAdmissionTestHarness.WireHash + 1);
        var server = new NetworkAdmissionState();
        NetworkAdmissionState.ServerEvaluator evaluator = debug ? EvaluateDebugIdentity : EvaluateReleaseVersion;
        server.PublishServer(true, evaluator);

        AdmissionDecision decision = server.EvaluateServer(in header, records, NetworkAdmissionTestHarness.SchemaHash);

        Assert.Equal(AdmissionReason.WireSchemaMismatch, decision.Reason);
        Assert.Equal(0, decision.ModIdLength);
    }

    [Theory]
    [InlineData(AdmissionCodec.ExchangeRevision, 0L, AdmissionReason.Accepted)]
    [InlineData(AdmissionCodec.ExchangeRevision, NetworkAdmissionTestHarness.WireHash, AdmissionReason.WireSchemaMismatch)]
    [InlineData(AdmissionCodec.ExchangeRevision + 1, 0L, AdmissionReason.BaseIncompatible)]
    public void An_empty_required_set_still_checks_the_exchange_and_wire(ushort revision, long wireHash, AdmissionReason reason)
    {
        byte[] records = NetworkAdmissionTestHarness.BuildRecords(("cosmetic", "1.0.0", ExpectedIdentity));
        var header = new AdmissionRequestHeader(revision, 1, NetworkAdmissionTestHarness.SchemaHash, wireHash);
        var server = new NetworkAdmissionState();
        server.PublishServer(false, EvaluateEmptyWire);

        Assert.False(server.HasRequiredClientMods);
        Assert.Equal(reason, server.EvaluateServer(in header, records, NetworkAdmissionTestHarness.SchemaHash).Reason);
    }

    [Fact]
    public void A_request_with_a_foreign_exchange_revision_cannot_be_published()
    {
        byte[] body = NetworkAdmissionTestHarness.BuildRequest(NetworkAdmissionTestHarness.WireHash);
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)(AdmissionCodec.ExchangeRevision + 1));
        var client = new NetworkAdmissionState();

        Assert.Throws<InvalidDataException>(() => client.PublishClient(body));
    }

    private static string? ModId(in AdmissionDecision decision)
    {
        if (decision.ModIdLength == 0) return null;
        Span<byte> buffer = stackalloc byte[AdmissionCodec.MaxModIdBytes];
        int length = decision.CopyModIdTo(buffer);
        return length == 0 ? null : Encoding.UTF8.GetString(buffer[..length]);
    }

    /// <summary>Debug mode: a differing projection identity is named, the version is not compared.</summary>
    private static AdmissionDecision EvaluateDebugIdentity(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        if (header.ProtocolSchemaHash != protocolSchemaHash) return new(AdmissionReason.BaseIncompatible, default);
        if (header.WireSchemaHash != NetworkAdmissionTestHarness.WireHash)
            return new(AdmissionReason.WireSchemaMismatch, default);
        ReadOnlySpan<byte> remaining = records;
        Assert.True(AdmissionCodec.TryReadRecord(ref remaining, out ReadOnlySpan<byte> id, out _,
            out ReadOnlySpan<byte> identity));
        Assert.True(remaining.IsEmpty);
        if (!identity.SequenceEqual(ExpectedIdentity)) return new AdmissionDecision(AdmissionReason.DebugHashMismatch, id);
        return new AdmissionDecision(AdmissionReason.Accepted, default);
    }

    /// <summary>Release mode: the declared version is compared ordinally, no identity is expected.</summary>
    private static AdmissionDecision EvaluateReleaseVersion(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        if (header.ProtocolSchemaHash != protocolSchemaHash) return new(AdmissionReason.BaseIncompatible, default);
        if (header.WireSchemaHash != NetworkAdmissionTestHarness.WireHash)
            return new(AdmissionReason.WireSchemaMismatch, default);
        ReadOnlySpan<byte> remaining = records;
        Assert.True(AdmissionCodec.TryReadRecord(ref remaining, out ReadOnlySpan<byte> id, out ReadOnlySpan<byte> version, out _));
        Assert.True(remaining.IsEmpty);
        if (!version.SequenceEqual("1.0.0"u8)) return new AdmissionDecision(AdmissionReason.ReleaseVersionMismatch, id);
        return new AdmissionDecision(AdmissionReason.Accepted, default);
    }

    private static AdmissionDecision EvaluateEmptyWire(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash) => new(header.WireSchemaHash == 0 ? AdmissionReason.Accepted : AdmissionReason.WireSchemaMismatch, default);
}
