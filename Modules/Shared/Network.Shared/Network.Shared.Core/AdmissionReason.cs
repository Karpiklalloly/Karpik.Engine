namespace Karpik.Engine.Shared.Network.Core;

/// <summary>Stable admission outcome carried in the decision frame. Values are part of the wire contract and never renumbered.</summary>
/// <remarks>An unknown byte on the receiving side is a rejection, not an admission.</remarks>
public enum AdmissionReason : byte
{
    Accepted = 0,
    BaseIncompatible = 1,
    MissingRequiredMod = 2,
    WireSchemaMismatch = 3,
    ReleaseVersionMismatch = 4,
    DebugHashMismatch = 5,
    InvalidExchange = 6,
}