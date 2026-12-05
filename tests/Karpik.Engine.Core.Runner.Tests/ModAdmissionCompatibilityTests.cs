using Karpik.Engine.Shared.Network.Core;
using Xunit;

/// <summary>AC-18: existing <see cref="INetworkManager"/> implementations keep compiling and stay legacy.</summary>
public sealed class ModAdmissionCompatibilityTests
{
    [Fact]
    public void Plain_network_manager_compiles_without_admission_members()
    {
        using var manager = new LegacyManager();
        INetworkManager api = manager;

        Assert.IsNotAssignableFrom<INetworkAdmission>(manager);
        Assert.Null(api.FirstPeer);
        api.PollEvents();
    }

    [Fact]
    public void Optional_admission_members_default_to_legacy_no_ops()
    {
        using var manager = new DefaultAdmissionManager();
        INetworkAdmission admission = manager;
        INetworkManager.PeerConnectionEventHandler admitted = _ => { };

        admission.PeerAdmittedEvent += admitted;
        admission.PeerAdmittedEvent -= admitted;
        admission.PeerAdmissionRejectedEvent += (_, _, _) => { };

        Assert.False(admission.TryConfigureAdmission(new NetworkAdmissionState(), false, TimeSpan.FromSeconds(1)));
        Assert.Null(((INetworkManager)manager).FirstPeer);
    }

    [Fact]
    public void Connection_request_defaults_to_no_admission_support()
    {
        IConnectionRequest request = new LegacyConnectionRequest();

        Assert.False(request.SupportsAdmission);
        Assert.Null(request.AcceptIfKey("key"));
    }

    private class LegacyManager : INetworkManager
    {
        public event INetworkManager.NetworkEventHandler? NetworkReceiveEvent { add { } remove { } }
        public event INetworkManager.PeerConnectionEventHandler? PeerConnectedEvent { add { } remove { } }
        public event INetworkManager.PeerDisconnectionEventHandler? PeerDisconnectedEvent { add { } remove { } }
        public event INetworkManager.ConnectionRequestEventHandler? ConnectionRequestEvent { add { } remove { } }

        public IPeer? FirstPeer => null;

        public int GetFreePort() => 0;
        public void ConfigureProtocolSchema(long schemaHash) { }
        public void Start(int port) { }
        public void Connect(string address, int port, string key) { }
        public void PollEvents() { }
        public void Stop() { }
        public void SendToAll(IWriter writer, DeliveryMethod deliveryMethod) { }
        public IWriter CreateWriter() => null!;
        public void Dispose() { }
    }

    private sealed class DefaultAdmissionManager : LegacyManager, INetworkAdmission
    {
    }

    private sealed class LegacyConnectionRequest : IConnectionRequest
    {
        public IPeer? AcceptIfKey(string key) => null;
    }
}