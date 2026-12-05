using System.Diagnostics;
using System.Text;
using Karpik.Engine.Shared.Network.Core;
using Xunit;

namespace Network.Codegen.Tests;

/// <summary>
/// Shared inputs for the admission tests: bounded request bodies, the loopback pump and the
/// pump-free comparator used where an empty required set is under test.
/// </summary>
internal static class NetworkAdmissionTestHarness
{
    public const long SchemaHash = 1347;
    public const long InitialRevision = 31;
    public const long WireHash = 0x5EED_0001;
    public const string Key = "admission-test";

    /// <summary>Short by design: no test sleeps longer than one configured exchange.</summary>
    public static readonly NetworkConfig Config = new() { AdmissionTimeout = TimeSpan.FromMilliseconds(400) };

    public static TimeSpan ExchangeTimeout => Config.AdmissionTimeout;

    public static byte[] Identity(byte fill)
    {
        byte[] identity = new byte[AdmissionCodec.ProjectionIdentityBytes];
        Array.Fill(identity, fill);
        return identity;
    }

    public static AdmissionRequestHeader Header(int recordCount, long protocolSchemaHash, long wireSchemaHash) =>
        new(AdmissionCodec.ExchangeRevision, (ushort)recordCount, protocolSchemaHash, wireSchemaHash);

    /// <summary>Encodes a well-formed record block; published requests and crafted raw frames share it.</summary>
    public static byte[] BuildRecords(params (string Id, string Version, byte[] Identity)[] records)
    {
        byte[] buffer = new byte[AdmissionCodec.MaxRequestBytes];
        int length = 0;
        foreach ((string id, string version, byte[] identity) in records)
        {
            Assert.True(AdmissionCodec.TryWriteRecord(
                buffer.AsSpan(length),
                Encoding.UTF8.GetBytes(id),
                Encoding.UTF8.GetBytes(version),
                identity,
                out int written));
            length += written;
        }
        return buffer[..length];
    }

    /// <summary>A complete request body exactly as <see cref="NetworkAdmissionState.PublishClient"/> expects it.</summary>
    public static byte[] BuildRequest(long wireSchemaHash, params (string Id, string Version, byte[] Identity)[] records)
    {
        byte[] encoded = BuildRecords(records);
        byte[] body = new byte[AdmissionCodec.RequestHeaderBytes + encoded.Length];
        Assert.True(AdmissionCodec.TryWriteRequestHeader(body, Header(records.Length, 0, wireSchemaHash)));
        encoded.CopyTo(body, AdmissionCodec.RequestHeaderBytes);
        return body;
    }

    /// <summary>Server comparator for an empty required set: a capable request is accepted without comparisons.</summary>
    public static AdmissionDecision AcceptAll(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash) => new(AdmissionReason.Accepted, default);

    public static void WriteValue(IWriter writer, int value)
    {
        writer.Reset();
        writer.Put((byte)PacketType.Command);
        writer.Put(value);
    }

    public static int ReadValue(IReader reader)
    {
        Assert.Equal((byte)PacketType.Command, reader.GetByte());
        return reader.GetInt();
    }

    public static void PumpUntil(Action pump, Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            pump();
            Thread.Sleep(1);
        }
        Assert.True(condition(), "Timed out pumping the LiteNetLib admission loopback.");
    }
}
