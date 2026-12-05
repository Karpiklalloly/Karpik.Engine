namespace Karpik.Engine.Shared.Network.Core;

/// <summary>Optional admission companion of <see cref="INetworkManager"/>; every member keeps the legacy default.</summary>
/// <remarks>A transport without this interface admits every connected peer exactly as before. Configure before Start/Connect.</remarks>
public interface INetworkAdmission : INetworkManager
{
    /// <summary>Peer, stable reason and the offending mod id as UTF-8 text; null when the reason names no mod.</summary>
    delegate void AdmissionRejectedHandler(IPeer peer, AdmissionReason reason, string? modId);

    /// <summary>Raised exactly once for a peer that becomes admitted, after <see cref="INetworkManager.PeerConnectedEvent"/>.</summary>
    event INetworkManager.PeerConnectionEventHandler? PeerAdmittedEvent { add { } remove { } }

    /// <summary>Raised at most once per peer, before <see cref="INetworkManager.PeerDisconnectedEvent"/>.</summary>
    event AdmissionRejectedHandler? PeerAdmissionRejectedEvent { add { } remove { } }

    /// <summary>True once <see cref="TryConfigureAdmission"/> succeeded on this transport; hosts use it to pick the gameplay-ready event.</summary>
    bool AdmissionArmed => false;

    /// <summary>Arm admission for this transport. Returns false when the transport cannot run the exchange.</summary>
    bool TryConfigureAdmission(NetworkAdmissionState? state, bool isServer, TimeSpan timeout) => false;
}