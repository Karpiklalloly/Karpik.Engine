namespace Karpik.Engine.Shared.Network.Core;

/// <summary>Fixed request header: exchange revision, record count, base protocol hash and wire aggregate.</summary>
public readonly record struct AdmissionRequestHeader(ushort Revision, ushort RecordCount, long ProtocolSchemaHash, long WireSchemaHash);