using Karpik.Engine.Core;
using Karpik.Engine.Shared.Network.Core;
using Microsoft.Extensions.Logging;

namespace Network.Server.LiteNetLib.Systems;

public class InitNetworkClientSystem(
    INetworkManager manager,
    INetworkProtocolSchema protocolSchema,
    NetworkConfig config,
    NetworkAdmissionState? admissionState = null) : ISystemInit
{
    public void Init()
    {
        long protocolSchemaHash = protocolSchema.ProtocolSchemaHash;
        manager.ConfigureProtocolSchema(protocolSchemaHash);
        ConfigureAdmission();
        manager.Start(config.Port);
    }

    /// <summary>Arms the admission gate before the port is bound; a state nobody published stays legacy.</summary>
    private void ConfigureAdmission()
    {
        if (manager is not INetworkAdmission admission)
        {
            if (admissionState?.HasRequiredClientMods == true)
                throw new InvalidOperationException(
                    "The active ModSet requires client mods, but the network transport does not support admission. Refusing to bind the port.");
            return;
        }
        if (admissionState is null || !admissionState.HasServerPolicy) return;
        if (!admission.TryConfigureAdmission(admissionState, isServer: true, config.AdmissionTimeout))
            throw new InvalidOperationException(
                "The network transport rejected the admission configuration. Refusing to bind the port.");
    }

}

public class UpdateNetworkClientSystem(INetworkManager manager) : ISystemBegin
{
    public void Begin()
    {
        manager.PollEvents();
    }
}

public class DestroyNetworkClientSystem : ISystemDestroy
{
    private readonly INetworkManager _manager;
    private readonly ILogger<DestroyNetworkClientSystem> _logger;

    public DestroyNetworkClientSystem(INetworkManager manager, ILogger<DestroyNetworkClientSystem> logger)
    {
        _manager = manager;
        _logger = logger;
        manager.NetworkReceiveEvent += ManagerOnNetworkReceiveEvent;
        manager.PeerConnectedEvent += ManagerOnPeerConnectedEvent;
        manager.PeerDisconnectedEvent += ManagerOnPeerDisconnectedEvent;
        manager.ConnectionRequestEvent += ManagerOnConnectionRequestEvent;
    }

    private void ManagerOnConnectionRequestEvent(IConnectionRequest request)
    {
        _logger.LogInformation("Connection request received");
    }

    private void ManagerOnNetworkReceiveEvent(IPeer peer, IReader reader, byte channel, DeliveryMethod deliveryMethod)
    {
    }

    private void ManagerOnPeerConnectedEvent(IPeer peer)
    {
        _logger.LogInformation("Peer {PeerId} connected", peer.Id);
    }

    private void ManagerOnPeerDisconnectedEvent(IPeer peer, IDisconnectInfo info)
    {
        _logger.LogInformation("Peer {PeerId} disconnected", peer.Id);
    }

    public void Destroy()
    {
        _manager.NetworkReceiveEvent -= ManagerOnNetworkReceiveEvent;
        _manager.PeerConnectedEvent -= ManagerOnPeerConnectedEvent;
        _manager.PeerDisconnectedEvent -= ManagerOnPeerDisconnectedEvent;
        _manager.ConnectionRequestEvent -= ManagerOnConnectionRequestEvent;
        _manager.Stop();
    }
}