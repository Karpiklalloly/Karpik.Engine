using System.Buffers.Binary;
using LiteNetLib.Utils;

namespace Karpik.Engine.Shared.Network.LiteNetLib;

/// <summary>Per-connection admission state. Kept separate from <see cref="PeerWireMode"/> and <see cref="LiteNetLibPeer.SchemaValidated"/>.</summary>
internal enum NetworkAdmissionStatus : byte
{
    Awaiting,
    Admitted,
    Rejected,
}

/// <summary>What a connection request announces after the key string; unknown remainders are never a prefix match.</summary>
internal enum RequestCapabilities : byte
{
    None,
    Revision,
    Admission,
    RevisionAndAdmission,
}

/// <summary>Connection-request trailers and the admission frame view reserved only while a peer is awaiting.</summary>
internal static class LiteNetLibAdmissionWire
{
    /// <summary>Capability marker appended after the key, in the same shape as the revision trailer.</summary>
    public const string Marker = "KPRKADM1";

    internal static ReadOnlySpan<byte> MarkerBytes => "KPRKADM1"u8;
    internal static ReadOnlySpan<byte> RevisionMarkerBytes => "KPRKREV1"u8;

    // Admission frames exist only in the Awaiting window, before any gameplay byte is delivered.
    // The value is above PacketType (0..2) and the revision envelope (3..4) and is never reused.
    internal const byte FrameType = 5;
    internal const byte RequestChunkKind = 1;
    internal const byte DecisionKind = 2;
    internal const int FrameHeaderBytes = 2;

    /// <summary>
    /// Reads the trailer after the key without consuming the reader; <paramref name="data"/> is left at the key start.
    /// </summary>
    /// <remarks>
    /// LiteNetLib writes a non-empty string as ushort(byteCount + 1) and an empty one as ushort(0).
    /// Only four exact remainders count: empty, revision, admission, and revision followed by admission.
    /// </remarks>
    internal static RequestCapabilities ReadCapabilities(in NetDataReader data)
    {
        ReadOnlySpan<byte> remaining = data.PeekRemainingBytesSpan();
        if (remaining.Length < sizeof(ushort)) return RequestCapabilities.None;
        ushort size = BinaryPrimitives.ReadUInt16LittleEndian(remaining);
        int keyBytes = size == 0 ? 0 : size - 1;
        int keyEnd = sizeof(ushort) + keyBytes;
        if (keyEnd > remaining.Length) return RequestCapabilities.None;

        ReadOnlySpan<byte> trailer = remaining[keyEnd..];
        if (trailer.IsEmpty) return RequestCapabilities.None;
        if (trailer.SequenceEqual(RevisionMarkerBytes)) return RequestCapabilities.Revision;
        if (trailer.SequenceEqual(MarkerBytes)) return RequestCapabilities.Admission;
        if (trailer.Length == RevisionMarkerBytes.Length + MarkerBytes.Length &&
            trailer[..RevisionMarkerBytes.Length].SequenceEqual(RevisionMarkerBytes) &&
            trailer[RevisionMarkerBytes.Length..].SequenceEqual(MarkerBytes))
            return RequestCapabilities.RevisionAndAdmission;
        return RequestCapabilities.None;
    }

    internal static bool HasAdmission(this RequestCapabilities capabilities) =>
        capabilities is RequestCapabilities.Admission or RequestCapabilities.RevisionAndAdmission;

    internal static bool HasRevision(this RequestCapabilities capabilities) =>
        capabilities is RequestCapabilities.Revision or RequestCapabilities.RevisionAndAdmission;
}