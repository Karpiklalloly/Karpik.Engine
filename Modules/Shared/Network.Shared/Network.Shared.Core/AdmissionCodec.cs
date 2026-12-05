using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace Karpik.Engine.Shared.Network.Core;

/// <summary>Wire format of one admission exchange: explicit little-endian, length-prefixed UTF-8, no reflection and no CLR layout.</summary>
/// <remarks>
/// Request body = <see cref="RequestHeaderBytes"/> header + records, carried in chunks shaped like a revision baseline chunk.
/// Every Try* member returns false for malformed, oversized or trailing input and never throws.
/// </remarks>
public static class AdmissionCodec
{
    /// <summary>Exchange revision this contract speaks. A different value is <see cref="AdmissionReason.BaseIncompatible"/>.</summary>
    public const ushort ExchangeRevision = 1;

    /// <summary>One frame fits in one LiteNetLib packet at the starting MTU.</summary>
    public const int MaxFrameBytes = IRevisionTransitionNetwork.MaxControlPayloadBytes;

    /// <summary>Whole request body, header and records, in bytes.</summary>
    public const int MaxRequestBytes = 64 * 1024;

    public const int MaxRecords = 256;
    public const int MaxModIdBytes = 128;
    public const int MaxVersionBytes = 64;

    /// <summary>SHA-256 width of the projection identity; a record carries 0 when the client has none.</summary>
    public const int ProjectionIdentityBytes = 32;

    /// <summary>ushort revision, ushort record count, long protocol schema hash, long wire aggregate.</summary>
    public const int RequestHeaderBytes = sizeof(ushort) + sizeof(ushort) + sizeof(long) + sizeof(long);

    /// <summary>Same shape as a revision baseline chunk: int total body bytes, int offset.</summary>
    public const int ChunkHeaderBytes = 2 * sizeof(int);
    public const int MaxChunkDataBytes = MaxFrameBytes - ChunkHeaderBytes;

    /// <summary>byte reason, byte mod id length.</summary>
    public const int DecisionHeaderBytes = sizeof(byte) + sizeof(byte);
    public const int MaxDecisionBytes = DecisionHeaderBytes + MaxModIdBytes;

    /// <summary>Offset of the protocol schema hash inside the request header; the client fills it at write time.</summary>
    public const int ProtocolSchemaHashOffset = sizeof(ushort) + sizeof(ushort);

    /// <summary>Record layout: byte id length, id, byte version length, version, byte digest length, digest.</summary>
    private const int RecordFixedBytes = 3;

    public static bool TryWriteRequestHeader(Span<byte> destination, in AdmissionRequestHeader header)
    {
        if (destination.Length < RequestHeaderBytes) return false;
        BinaryPrimitives.WriteUInt16LittleEndian(destination, header.Revision);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[sizeof(ushort)..], header.RecordCount);
        BinaryPrimitives.WriteInt64LittleEndian(destination[ProtocolSchemaHashOffset..], header.ProtocolSchemaHash);
        BinaryPrimitives.WriteInt64LittleEndian(destination[(ProtocolSchemaHashOffset + sizeof(long))..], header.WireSchemaHash);
        return true;
    }

    public static bool TryReadRequestHeader(ReadOnlySpan<byte> source, out AdmissionRequestHeader header)
    {
        header = default;
        if (source.Length < RequestHeaderBytes) return false;
        header = new AdmissionRequestHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(source),
            BinaryPrimitives.ReadUInt16LittleEndian(source[sizeof(ushort)..]),
            BinaryPrimitives.ReadInt64LittleEndian(source[ProtocolSchemaHashOffset..]),
            BinaryPrimitives.ReadInt64LittleEndian(source[(ProtocolSchemaHashOffset + sizeof(long))..]));
        return true;
    }

    public static bool TryWriteRecord(Span<byte> destination, ReadOnlySpan<byte> modId, ReadOnlySpan<byte> version,
        ReadOnlySpan<byte> projectionIdentity, out int written)
    {
        written = 0;
        if (modId.Length is 0 or > MaxModIdBytes || version.Length > MaxVersionBytes ||
            projectionIdentity.Length is not (0 or ProjectionIdentityBytes) || !IsValidUtf8(modId) ||
            !IsValidUtf8(version))
            return false;
        int length = RecordFixedBytes + modId.Length + version.Length + projectionIdentity.Length;
        if (destination.Length < length) return false;
        destination[0] = (byte)modId.Length;
        modId.CopyTo(destination[1..]);
        destination[1 + modId.Length] = (byte)version.Length;
        version.CopyTo(destination[(2 + modId.Length)..]);
        destination[2 + modId.Length + version.Length] = (byte)projectionIdentity.Length;
        projectionIdentity.CopyTo(destination[(RecordFixedBytes + modId.Length + version.Length)..]);
        written = length;
        return true;
    }

    /// <summary>Reads one record and advances <paramref name="records"/> past it; the spans into it stay borrowed.</summary>
    public static bool TryReadRecord(ref ReadOnlySpan<byte> records, out ReadOnlySpan<byte> modId,
        out ReadOnlySpan<byte> version, out ReadOnlySpan<byte> projectionIdentity)
    {
        modId = default;
        version = default;
        projectionIdentity = default;
        if (records.Length < RecordFixedBytes) return false;
        int idLength = records[0];
        if (idLength is 0 or > MaxModIdBytes) return false;
        int idEnd = 1 + idLength;
        if (records.Length < idEnd + 2) return false;
        int versionLength = records[idEnd];
        if (versionLength > MaxVersionBytes) return false;
        int versionEnd = idEnd + 1 + versionLength;
        if (records.Length < versionEnd + 1) return false;
        int digestLength = records[versionEnd];
        if (digestLength is not (0 or ProjectionIdentityBytes)) return false;
        int end = versionEnd + 1 + digestLength;
        if (records.Length < end) return false;
        ReadOnlySpan<byte> id = records.Slice(1, idLength);
        ReadOnlySpan<byte> declaredVersion = records.Slice(idEnd + 1, versionLength);
        if (!IsValidUtf8(id) || !IsValidUtf8(declaredVersion)) return false;
        modId = id;
        version = declaredVersion;
        projectionIdentity = records.Slice(versionEnd + 1, digestLength);
        records = records[end..];
        return true;
    }

    /// <summary>Validates a whole record block: count, structure, duplicate ids and trailing bytes.</summary>
    public static bool TryValidateRecords(ReadOnlySpan<byte> records, int recordCount)
    {
        if (recordCount is < 0 or > MaxRecords) return false;
        Span<int> offsets = stackalloc int[MaxRecords];
        Span<byte> lengths = stackalloc byte[MaxRecords];
        ReadOnlySpan<byte> remaining = records;
        int start = 0;
        for (int i = 0; i < recordCount; i++)
        {
            int before = remaining.Length;
            if (!TryReadRecord(ref remaining, out ReadOnlySpan<byte> modId, out _, out _)) return false;
            offsets[i] = start + 1;
            lengths[i] = (byte)modId.Length;
            start += before - remaining.Length;
        }
        if (!remaining.IsEmpty) return false;
        for (int i = 0; i < recordCount; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (lengths[i] != lengths[j]) continue;
                if (records.Slice(offsets[i], lengths[i]).SequenceEqual(records.Slice(offsets[j], lengths[j])))
                    return false;
            }
        }
        return true;
    }

    public static bool TryWriteRequestChunk(Span<byte> frame, int totalBytes, int offset, ReadOnlySpan<byte> data,
        out int written)
    {
        written = 0;
        if (totalBytes is < RequestHeaderBytes or > MaxRequestBytes || offset < 0 || offset >= totalBytes ||
            data.Length != Math.Min(MaxChunkDataBytes, totalBytes - offset) || frame.Length < ChunkHeaderBytes + data.Length)
            return false;
        BinaryPrimitives.WriteInt32LittleEndian(frame, totalBytes);
        BinaryPrimitives.WriteInt32LittleEndian(frame[sizeof(int)..], offset);
        data.CopyTo(frame[ChunkHeaderBytes..]);
        written = ChunkHeaderBytes + data.Length;
        return true;
    }

    public static bool TryReadRequestChunk(ReadOnlySpan<byte> payload, out int totalBytes, out int offset,
        out ReadOnlySpan<byte> data)
    {
        totalBytes = 0;
        offset = 0;
        data = default;
        if (payload.Length is <= ChunkHeaderBytes or > MaxFrameBytes) return false;
        totalBytes = BinaryPrimitives.ReadInt32LittleEndian(payload);
        offset = BinaryPrimitives.ReadInt32LittleEndian(payload[sizeof(int)..]);
        if (totalBytes is < RequestHeaderBytes or > MaxRequestBytes || offset < 0 || offset >= totalBytes) return false;
        data = payload[ChunkHeaderBytes..];
        return data.Length == Math.Min(MaxChunkDataBytes, totalBytes - offset);
    }

    public static bool TryWriteDecision(Span<byte> destination, in AdmissionDecision decision, out int written)
    {
        written = 0;
        if ((byte)decision.Reason > (byte)AdmissionReason.InvalidExchange) return false;
        int idLength = decision.ModIdLength;
        if (destination.Length < DecisionHeaderBytes + idLength) return false;
        destination[0] = (byte)decision.Reason;
        destination[1] = (byte)idLength;
        decision.CopyModIdTo(destination[DecisionHeaderBytes..]);
        written = DecisionHeaderBytes + idLength;
        return true;
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> value)
    {
        while (!value.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(value, out _, out int consumed) != OperationStatus.Done) return false;
            value = value[consumed..];
        }
        return true;
    }

    /// <summary>Strict one-frame decision; an unknown reason byte fails so the caller rejects the peer.</summary>
    public static bool TryReadDecision(ReadOnlySpan<byte> payload, out AdmissionDecision decision)
    {
        decision = default;
        if (payload.Length is < DecisionHeaderBytes or > MaxDecisionBytes) return false;
        byte reason = payload[0];
        if (reason > (byte)AdmissionReason.InvalidExchange || payload[1] != payload.Length - DecisionHeaderBytes) return false;
        decision = new AdmissionDecision((AdmissionReason)reason, payload[DecisionHeaderBytes..]);
        return true;
    }
}