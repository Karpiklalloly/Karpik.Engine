using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Karpik.Engine.Shared.Network.Core;

namespace Karpik.Engine.Shared.Modding.Lua;

/// <summary>Pure admission policy over the published ModSet: the required client closure, projection identities and the server comparison.</summary>
/// <remarks>
/// Every member is cold path: the input is built once while a revision is prepared, never per connection.
/// The closure walks only non-optional <c>dependencies.shared</c>/<c>dependencies.client</c> edges from the published
/// <see cref="ModStartupDependencies"/>; it never uses <c>Resolution.DirectTargetsById</c> and never enumerates directories.
/// </remarks>
internal static class LuaModAdmissionPolicy
{
    /// <summary>Framing tag of the projection identity recipe; identities are never compared across domains.</summary>
    private const string ProjectionDomainTag = "Karpik.LuaAdmission.Projection.v1";

#if DEBUG
    /// <summary>Debug servers compare the scripted projection identity instead of the declared version.</summary>
    internal const bool CompareProjectionIdentity = true;
#else
    internal const bool CompareProjectionIdentity = false;
#endif

    /// <summary>Builds the staged admission input; <paramref name="compareIdentity"/> is fixed for the whole session.</summary>
    internal static LuaAdmissionInput? Build(ExecutionSide side, ModStartupDependencies? composition,
        IReadOnlyList<ModContainer> containers, IRevisionReplicaProjection? wire, bool compareIdentity,
        CancellationToken cancellationToken, IReadOnlyDictionary<string, ClientProjection>? projections = null)
    {
        long wireSchemaHash = wire?.SchemaHash ?? 0;
        if (composition is null)
            return side == ExecutionSide.Server ? LuaAdmissionInput.EmptyServer : null;
        return side == ExecutionSide.Server
            ? BuildServer(composition, containers, wireSchemaHash, compareIdentity, cancellationToken, projections)
            : BuildClient(composition, wireSchemaHash, cancellationToken);
    }

    internal readonly record struct ClientProjection(string SharedIdentity, byte[] Identity);

    // The capture worker only sees immutable package metadata, not simulation VMs or ECS state.
    internal static Dictionary<string, ClientProjection> CaptureClientProjections(ModStartupDependencies composition,
        CancellationToken cancellationToken)
    {
        var required = RequiredClosure(composition, cancellationToken);
        var projections = new Dictionary<string, ClientProjection>(required.Count, StringComparer.Ordinal);
        int remainingFiles = LuaSourceCapture.MaximumSetFiles;
        int remainingBytes = LuaSourceCapture.MaximumSetBytes;
        foreach (string id in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = composition.PackagesById[id].Definition;
            if (definition.MetaData.ContentOnly)
                throw new InvalidDataException($"Mod '{id}' is contentOnly and cannot be required for the client on a Debug server.");
            try
            {
                var (shared, client, files, bytes) = LuaSourceCapture.CaptureClientProjection(
                    definition.Directory, remainingFiles, remainingBytes, cancellationToken);
                remainingFiles -= files;
                remainingBytes -= bytes;
                projections.Add(id, new ClientProjection(shared, ProjectionIdentity(shared, client)));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                throw new InvalidDataException($"Mod '{id}' has no readable Shared/ and Client/ Lua projection on a Debug server: {error.Message}", error);
            }
        }
        return projections;
    }

    /// <summary>Ordinal, deduplicated required client ids derived from the published composition; the pure unit under test.</summary>
    internal static ImmutableArray<string> RequiredClientMods(ModStartupDependencies composition,
        CancellationToken cancellationToken = default) =>
        RequiredClosure(composition, cancellationToken).ToImmutableArray();

    private static LuaAdmissionInput BuildClient(ModStartupDependencies composition, long wireSchemaHash,
        CancellationToken cancellationToken)
    {
        int count = composition.NodesById.Count;
        if (count > AdmissionCodec.MaxRecords)
            throw new InvalidDataException($"The client ModSet exceeds {AdmissionCodec.MaxRecords} admission records.");
        var records = new (byte[] Id, byte[] Version, byte[] Identity)[count];
        int index = 0;
        // Every active mod is advertised; the server ignores entries it does not require.
        foreach (string id in composition.NodesById.Keys.Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] idBytes = Encoding.UTF8.GetBytes(id);
            byte[] versionBytes = Encoding.UTF8.GetBytes(composition.NodesById[id].Version ?? string.Empty);
            RequireProtocolBounds(id, idBytes.Length, versionBytes.Length);
            byte[] identity = [];
            // Identity is captured for both configurations; only a Debug server compares it.
            if (composition.PackagesById[id].Definition.ScriptSource is { Side: ExecutionSide.Client } source)
                identity = ProjectionIdentity(source.SharedIdentity, source.SideIdentity);
            records[index++] = (idBytes, versionBytes, identity);
        }

        var body = new byte[AdmissionCodec.MaxRequestBytes];
        int offset = AdmissionCodec.RequestHeaderBytes;
        foreach (var record in records)
        {
            if (!AdmissionCodec.TryWriteRecord(body.AsSpan(offset), record.Id, record.Version, record.Identity,
                    out int written))
                throw new InvalidDataException(
                    $"Admission record for mod '{Encoding.UTF8.GetString(record.Id)}' exceeds the protocol limits.");
            offset += written;
        }
        if (!AdmissionCodec.TryWriteRequestHeader(body, new AdmissionRequestHeader(AdmissionCodec.ExchangeRevision,
                (ushort)count, 0, wireSchemaHash)))
            throw new InvalidDataException("The client admission request header does not fit the protocol.");
        return LuaAdmissionInput.ForClient(body.AsSpan(0, offset).ToArray());
    }

    private static LuaAdmissionInput BuildServer(ModStartupDependencies composition, IReadOnlyList<ModContainer> containers,
        long wireSchemaHash, bool compareIdentity, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, ClientProjection>? projections)
    {
        var required = RequiredClosure(composition, cancellationToken);
        RequireWireCoverage(containers, required);

        var sources = compareIdentity ? PreparedSources(containers) : null;
        var entries = new LuaAdmissionInput.Requirement[required.Count];
        int index = 0;
        foreach (string id in required)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] idBytes = Encoding.UTF8.GetBytes(id);
            byte[] versionBytes = Encoding.UTF8.GetBytes(composition.NodesById[id].Version ?? string.Empty);
            RequireProtocolBounds(id, idBytes.Length, versionBytes.Length);
            byte[] identity = compareIdentity ? ExpectedIdentity(id, sources!, projections) : [];
            entries[index++] = new LuaAdmissionInput.Requirement(idBytes, versionBytes, identity);
        }
        return LuaAdmissionInput.ForServer(entries, wireSchemaHash, compareIdentity);
    }

    /// <summary>Roots are active mods marked <see cref="ModMetaData.RequiredForClient"/>; only mandatory shared/client edges spread.</summary>
    private static SortedSet<string> RequiredClosure(ModStartupDependencies composition, CancellationToken cancellationToken)
    {
        var required = new SortedSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var (id, package) in composition.PackagesById.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!package.Definition.MetaData.RequiredForClient) continue;
            if (package.Definition.MetaData.ContentOnly)
                throw new InvalidDataException($"Mod '{id}' is contentOnly and cannot be required for the client.");
            if (required.Add(id)) pending.Enqueue(id);
        }
        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string source = pending.Dequeue();
            var dependencies = composition.PackagesById[source].Dependencies;
            // A target reached both optionally and mandatorily is required; dependencies.server never spreads.
            Expand(source, dependencies.Shared);
            Expand(source, dependencies.Client);
        }
        if (required.Count > LuaSourceCapture.MaximumPackages)
            throw new InvalidDataException(
                $"The required client ModSet exceeds {LuaSourceCapture.MaximumPackages} packages.");
        return required;

        void Expand(string source, ImmutableArray<ModDependencyDeclaration> declarations)
        {
            foreach (var declaration in declarations)
            {
                if (declaration.Optional) continue;
                if (!composition.NodesById.ContainsKey(declaration.Id))
                    throw new InvalidDataException($"Mod '{source}' requires client mod '{declaration.Id}' " +
                        "but it is not part of the active ModSet.");
                if (required.Add(declaration.Id)) pending.Enqueue(declaration.Id);
            }
        }
    }

    private static void RequireWireCoverage(IReadOnlyList<ModContainer> containers, SortedSet<string> required)
    {
        foreach (var container in containers)
        {
            if (container.Runtime is not LuaScriptRuntime { WireComponents.Length: > 0 } runtime) continue;
            string id = container.ModDefinition.MetaData.Id;
            if (required.Contains(id)) continue;
            throw new InvalidDataException($"Mod '{id}' declares wire component '{runtime.WireComponents[0].Id}' " +
                "but is not required for the client; mark it requiredForClient or remove the wire declaration.");
        }
    }

    private static Dictionary<string, ModScriptSource> PreparedSources(IReadOnlyList<ModContainer> containers)
    {
        var sources = new Dictionary<string, ModScriptSource>(containers.Count, StringComparer.Ordinal);
        foreach (var container in containers)
            if (container.ModDefinition.ScriptSource is { } source)
                sources[container.ModDefinition.MetaData.Id] = source;
        return sources;
    }

    private static byte[] ExpectedIdentity(string id, Dictionary<string, ModScriptSource> sources,
        IReadOnlyDictionary<string, ClientProjection>? projections)
    {
        if (projections is null || !projections.TryGetValue(id, out var projection) || !sources.TryGetValue(id, out var prepared))
            throw new InvalidDataException($"Mod '{id}' has no prepared client projection or Shared identity for the admission snapshot.");
        if (!string.Equals(projection.SharedIdentity, prepared.SharedIdentity, StringComparison.Ordinal))
            throw new InvalidDataException($"Mod '{id}' Shared Lua slice changed after preparation.");
        return projection.Identity;
    }

    /// <summary>Domain-tagged, length-framed recipe over the scripted projection; the server SideIdentity is never an input.</summary>
    private static byte[] ProjectionIdentity(string sharedIdentity, string clientSideIdentity)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(ProjectionDomainTag);
        writer.Write(sharedIdentity);
        writer.Write(clientSideIdentity);
        writer.Flush();
        return SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private static void RequireProtocolBounds(string id, int idBytes, int versionBytes)
    {
        if (idBytes > AdmissionCodec.MaxModIdBytes)
            throw new InvalidDataException(
                $"Mod id '{id}' exceeds {AdmissionCodec.MaxModIdBytes} UTF-8 bytes and cannot be admitted.");
        if (versionBytes > AdmissionCodec.MaxVersionBytes)
            throw new InvalidDataException(
                $"Mod '{id}' version exceeds {AdmissionCodec.MaxVersionBytes} UTF-8 bytes and cannot be admitted.");
    }
}

/// <summary>Immutable admission input staged on a prepared revision; publishing is the only observable side effect.</summary>
internal sealed class LuaAdmissionInput
{
    internal readonly record struct Requirement(byte[] IdBytes, byte[] VersionBytes, byte[] ProjectionIdentity);

    private readonly byte[]? _clientRequestBody;
    private readonly Requirement[]? _required;
    private readonly FrozenDictionary<string, int>? _requiredIndex;
    private readonly long _wireSchemaHash;
    private readonly bool _compareIdentity;

    private LuaAdmissionInput(byte[] clientRequestBody)
    {
        _clientRequestBody = clientRequestBody;
        _required = null;
    }

    private LuaAdmissionInput(Requirement[] required, long wireSchemaHash, bool compareIdentity)
    {
        _required = required;
        if (required.Length != 0)
        {
            var index = new Dictionary<string, int>(required.Length, StringComparer.Ordinal);
            for (int i = 0; i < required.Length; i++) index.Add(Encoding.UTF8.GetString(required[i].IdBytes), i);
            _requiredIndex = index.ToFrozenDictionary(StringComparer.Ordinal);
        }
        _wireSchemaHash = wireSchemaHash;
        _compareIdentity = compareIdentity;
    }

    internal static LuaAdmissionInput EmptyServer { get; } = new([], 0, false);

    internal static LuaAdmissionInput ForClient(byte[] requestBody) => new(requestBody);

    internal static LuaAdmissionInput ForServer(Requirement[] required, long wireSchemaHash, bool compareIdentity) =>
        new(required, wireSchemaHash, compareIdentity);

    /// <summary>Publishes the staged input once; the transport reads only complete snapshots afterwards.</summary>
    internal void Publish(NetworkAdmissionState state)
    {
        if (_required is null)
        {
            if (_clientRequestBody is not null) state.PublishClient(_clientRequestBody);
            return;
        }
        state.PublishServer(_required.Length != 0, Evaluate);
    }

    /// <summary>Pure comparison over the decoded request: no I/O, clocks or service lookup.</summary>
    private AdmissionDecision Evaluate(in AdmissionRequestHeader header, ReadOnlySpan<byte> records,
        long protocolSchemaHash)
    {
        if (header.RecordCount > AdmissionCodec.MaxRecords)
            return new AdmissionDecision(AdmissionReason.InvalidExchange, default);

        var required = _required!;
        Span<byte> matches = stackalloc byte[required.Length];
        matches.Clear();
        Span<char> idChars = stackalloc char[AdmissionCodec.MaxModIdBytes];
        var lookup = _requiredIndex?.GetAlternateLookup<ReadOnlySpan<char>>();
        for (int i = 0; i < header.RecordCount; i++)
        {
            if (!AdmissionCodec.TryReadRecord(ref records, out var id, out var version, out var identity))
                return new AdmissionDecision(AdmissionReason.InvalidExchange, default);
            if (lookup is not { } index) continue;
            int length = Encoding.UTF8.GetChars(id, idChars);
            if (!index.TryGetValue(idChars[..length], out int slot)) continue;
            if (matches[slot] != 0) return new AdmissionDecision(AdmissionReason.InvalidExchange, default);
            bool match = _compareIdentity ? identity.SequenceEqual(required[slot].ProjectionIdentity)
                : version.SequenceEqual(required[slot].VersionBytes);
            matches[slot] = match ? (byte)1 : (byte)2;
        }
        if (!records.IsEmpty) return new AdmissionDecision(AdmissionReason.InvalidExchange, default);

        int missing = matches.IndexOf((byte)0);
        if (missing >= 0)
            return new AdmissionDecision(AdmissionReason.MissingRequiredMod, required[missing].IdBytes);
        if (header.WireSchemaHash != _wireSchemaHash)
            return new AdmissionDecision(AdmissionReason.WireSchemaMismatch, default);
        int mismatch = matches.IndexOf((byte)2);
        return mismatch >= 0
            ? new AdmissionDecision(_compareIdentity ? AdmissionReason.DebugHashMismatch : AdmissionReason.ReleaseVersionMismatch,
                required[mismatch].IdBytes)
            : new AdmissionDecision(AdmissionReason.Accepted, default);
    }
}
