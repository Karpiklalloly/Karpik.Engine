using Karpik.Engine.Core;
using Karpik.Engine.Shared.Network.Core;
using Microsoft.Extensions.Logging;

namespace Karpik.Engine.Client.Network.LiteNetLib.Systems;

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
        manager.Start(0);
        manager.Connect(config.Address, config.Port, config.Key);
    }

    /// <summary>Opts in before Start/Connect when preparation published a client request; otherwise stays legacy.</summary>
    private void ConfigureAdmission()
    {
        if (manager is not INetworkAdmission admission || admissionState is null) return;
        if (!admissionState.HasClientRequest) return;
        if (!admission.TryConfigureAdmission(admissionState, isServer: false, config.AdmissionTimeout))
            throw new InvalidOperationException(
                "The network transport rejected the admission configuration; connecting is refused.");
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
        _manager.Stop();
    }
}