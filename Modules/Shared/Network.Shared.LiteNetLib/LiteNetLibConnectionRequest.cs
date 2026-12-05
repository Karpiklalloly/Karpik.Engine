using Karpik.Engine.Shared.Network.Core;
using LiteNetLib;

namespace Karpik.Engine.Shared.Network.LiteNetLib;

public sealed class LiteNetLibConnectionRequest : IConnectionRequest
{
    private readonly LiteNetLibNetworkManager _owner;
    private readonly ConnectionRequest _request;
    private readonly RequestCapabilities _capabilities;

    internal LiteNetLibConnectionRequest(LiteNetLibNetworkManager owner, ConnectionRequest request)
    {
        _owner = owner;
        _request = request;
        // Captured before anyone consumes the key, so the flag stays stable across AcceptIfKey.
        _capabilities = LiteNetLibAdmissionWire.ReadCapabilities(request.Data);
    }

    /// <summary>Non-destructive parse of the bytes after the key; never consumes the request or its key string.</summary>
    public bool SupportsAdmission => _capabilities.HasAdmission();

    public IPeer? AcceptIfKey(string key) => _owner.AcceptIfKey(_request, key);
}