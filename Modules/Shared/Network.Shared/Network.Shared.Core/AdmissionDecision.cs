using System.Runtime.CompilerServices;

namespace Karpik.Engine.Shared.Network.Core;

[InlineArray(AdmissionCodec.MaxModIdBytes)]
internal struct ModIdBuffer
{
    private byte _element;
}

/// <summary>Admission outcome plus the bounded UTF-8 id of the offending mod; no managed reference is held.</summary>
/// <remarks>The id is opaque UTF-8 compared ordinally; it is empty for reasons that do not name a mod.</remarks>
public readonly struct AdmissionDecision
{
    private readonly AdmissionReason _reason;
    private readonly ModIdBuffer _modId;
    private readonly int _modIdLength;

    /// <remarks>Ids beyond the protocol bound are cut, never thrown: the decision path runs inside the transport pump.</remarks>
    public AdmissionDecision(AdmissionReason reason, ReadOnlySpan<byte> modId)
    {
        _reason = reason;
        _modIdLength = Math.Min(modId.Length, AdmissionCodec.MaxModIdBytes);
        ModIdBuffer buffer = default;
        for (int i = 0; i < _modIdLength; i++) buffer[i] = modId[i];
        _modId = buffer;
    }

    public AdmissionReason Reason => _reason;

    /// <summary>Number of id bytes carried, 0 when the reason does not name a mod.</summary>
    public int ModIdLength => _modIdLength;

    /// <summary>Copies the mod id into <paramref name="destination"/> and returns the bytes written; 0 when it does not fit.</summary>
    public int CopyModIdTo(Span<byte> destination)
    {
        if (destination.Length < _modIdLength) return 0;
        ModIdBuffer buffer = _modId;
        for (int i = 0; i < _modIdLength; i++) destination[i] = buffer[i];
        return _modIdLength;
    }
}