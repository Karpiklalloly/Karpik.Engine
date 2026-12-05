namespace Karpik.Engine.Shared.Network.Core;

public interface IConnectionRequest
{
    /// <summary>True when the connection data carries the admission marker after the key.</summary>
    public bool SupportsAdmission => false;
    public IPeer? AcceptIfKey(string key);
}