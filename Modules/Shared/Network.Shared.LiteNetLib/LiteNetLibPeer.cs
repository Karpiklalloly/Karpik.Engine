using Karpik.Engine.Shared.Network.Core;
using LiteNetLib;
using ConnectionState = Karpik.Engine.Shared.Network.Core.ConnectionState;
using DeliveryMethod = Karpik.Engine.Shared.Network.Core.DeliveryMethod;

namespace Karpik.Engine.Shared.Network.LiteNetLib;

internal enum PeerWireMode : byte
{
    Legacy,
    AwaitingServerHandshake,
    Revision,
}

public sealed class LiteNetLibPeer : IPeer
{
    internal LiteNetLibPeer(LiteNetLibNetworkManager owner, NetPeer peer)
    {
        Owner = owner;
        RawPeer = peer;
        // An unconfigured manager keeps today's behaviour; GetPeer moves an armed client to Awaiting.
        Admission = NetworkAdmissionStatus.Admitted;
    }

    internal LiteNetLibNetworkManager Owner { get; }
    internal NetPeer RawPeer { get; }
    internal PeerWireMode WireMode { get; set; }
    internal bool SchemaValidated { get; set; }

    /// <summary>Gameplay gate. Anything but <see cref="NetworkAdmissionStatus.Admitted"/> drops, never buffers, bytes.</summary>
    internal NetworkAdmissionStatus Admission { get; set; }

    /// <summary>Monotonic exchange deadline in <see cref="System.Diagnostics.Stopwatch"/> ticks; 0 when not awaiting.</summary>
    internal long AdmissionDeadline { get; set; }

    internal bool AdmissionQueued { get; set; }
    internal bool AdmissionNotified { get; set; }

    /// <summary>True when this peer announced the marker and owes one request/decision exchange.</summary>
    internal bool AdmissionExchangeExpected { get; set; }

    /// <summary>One bounded reassembly buffer, rented only after the first chunk's declared total validates.</summary>
    internal byte[]? AdmissionRequestBuffer { get; set; }
    internal int AdmissionRequestTotal { get; set; }
    internal int AdmissionRequestReceived { get; set; }

    internal bool InGameplayRoster { get; set; }

    public int Id => RawPeer.Id;
    public ConnectionState ConnectionState => (ConnectionState)RawPeer.ConnectionState;

    public void Disconnect() => RawPeer.Disconnect();

    public void Send(IWriter writer, DeliveryMethod deliveryMethod) => Owner.SendGameplay(this, writer, deliveryMethod);
}