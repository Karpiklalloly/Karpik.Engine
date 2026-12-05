using System.Buffers.Binary;
using System.Composition;
using Karpik.Engine.Core;

namespace Karpik.Engine.Shared.Network.Core;

/// <summary>Single readiness holder for one side: the prepared client request body or the pure server comparison.</summary>
/// <remarks>
/// Publish once at startup and again only with an accepted ModSet change. Every read takes one immutable snapshot,
/// so an exchange never observes a half-published state. No Modding type is referenced here.
/// </remarks>
[Export(typeof(NetworkAdmissionState))]
[ServiceRegistration(ModuleScope.Simulation, ServiceLifetime.Singleton)]
public sealed class NetworkAdmissionState
{
    /// <summary>Pure comparison over an already decoded request: no I/O, clocks or service lookup.</summary>
    public delegate AdmissionDecision ServerEvaluator(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash);

    private sealed class Snapshot(bool isServer, bool hasRequiredClientMods, byte[]? clientRequestBody,
        ServerEvaluator? evaluator)
    {
        public bool IsServer { get; } = isServer;
        public bool HasRequiredClientMods { get; } = hasRequiredClientMods;
        public byte[]? ClientRequestBody { get; } = clientRequestBody;
        public ServerEvaluator? Evaluator { get; } = evaluator;
    }

    private volatile Snapshot? _snapshot;

    /// <summary>True when unmarked clients must be rejected because the server requires client mods.</summary>
    public bool HasRequiredClientMods => _snapshot?.HasRequiredClientMods ?? false;

    /// <summary>True when this side published a client request body, i.e. the exchange has something to send.</summary>
    public bool HasClientRequest => _snapshot?.ClientRequestBody is not null;

    /// <summary>True when this side published a server policy, including one without required mods.</summary>
    public bool HasServerPolicy => _snapshot is { IsServer: true };

    /// <summary>Publishes the encoded request body of this client. The protocol schema hash stays 0 until <see cref="WriteClientRequest"/>.</summary>
    /// <exception cref="InvalidDataException">The body is not a well-formed, in-limit admission request.</exception>
    public void PublishClient(ReadOnlySpan<byte> requestBody)
    {
        if (requestBody.Length is < AdmissionCodec.RequestHeaderBytes or > AdmissionCodec.MaxRequestBytes)
            throw new InvalidDataException("Admission request size is outside the protocol limits.");
        if (!AdmissionCodec.TryReadRequestHeader(requestBody, out AdmissionRequestHeader header) ||
            !AdmissionCodec.TryValidateRecords(requestBody[AdmissionCodec.RequestHeaderBytes..], header.RecordCount))
            throw new InvalidDataException("Admission request body is not a valid admission request.");
        if (header.Revision != AdmissionCodec.ExchangeRevision)
            throw new InvalidDataException("Admission request carries an unsupported exchange revision.");
        _snapshot = new Snapshot(isServer: false, hasRequiredClientMods: false,
            clientRequestBody: requestBody.ToArray(), evaluator: null);
    }

    /// <summary>Publishes a client request without mod records or a wire projection.</summary>
    public void PublishEmptyClient()
    {
        Span<byte> body = stackalloc byte[AdmissionCodec.RequestHeaderBytes];
        AdmissionCodec.TryWriteRequestHeader(body, new AdmissionRequestHeader(AdmissionCodec.ExchangeRevision, 0, 0, 0));
        PublishClient(body);
    }

    /// <summary>Publishes the server policy for a host without required mods or a wire projection.</summary>
    public void PublishEmptyServer() => PublishServer(false,
        static (in AdmissionRequestHeader header, ReadOnlySpan<byte> _, long _) =>
            Outcome(header.WireSchemaHash == 0 ? AdmissionReason.Accepted : AdmissionReason.WireSchemaMismatch));

    /// <summary>Publishes the server evaluator, including when no client mods are required.</summary>
    public void PublishServer(bool hasRequiredClientMods, ServerEvaluator evaluator)
    {
        ArgumentNullException.ThrowIfNull(evaluator);
        _snapshot = new Snapshot(isServer: true, hasRequiredClientMods: hasRequiredClientMods,
            clientRequestBody: null, evaluator: evaluator);
    }

    /// <summary>Copies the published client request into <paramref name="destination"/> and fills the protocol schema hash.</summary>
    /// <returns>Body bytes to chunk into frames, or 0 when this side has no prepared client request.</returns>
    public int WriteClientRequest(Span<byte> destination, long protocolSchemaHash)
    {
        Snapshot? snapshot = _snapshot;
        if (snapshot is null || snapshot.ClientRequestBody is null) return 0;
        byte[] body = snapshot.ClientRequestBody;
        if (destination.Length < body.Length) return 0;
        body.AsSpan().CopyTo(destination);
        BinaryPrimitives.WriteInt64LittleEndian(destination[AdmissionCodec.ProtocolSchemaHashOffset..], protocolSchemaHash);
        return body.Length;
    }

    /// <summary>One decision per request. Without a published server side the peer is rejected as <see cref="AdmissionReason.InvalidExchange"/>.</summary>
    public AdmissionDecision EvaluateServer(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        Snapshot? snapshot = _snapshot;
        if (snapshot is null || !snapshot.IsServer) return Outcome(AdmissionReason.InvalidExchange);
        ServerEvaluator? evaluator = snapshot.Evaluator;
        if (evaluator is null) return Outcome(AdmissionReason.InvalidExchange);
        if (header.Revision != AdmissionCodec.ExchangeRevision || header.ProtocolSchemaHash != protocolSchemaHash)
            return Outcome(AdmissionReason.BaseIncompatible);
        return evaluator(in header, records, protocolSchemaHash);
    }

    private static AdmissionDecision Outcome(AdmissionReason reason) => new(reason, default);
}