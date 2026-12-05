using Karpik.Content.Core;
using Karpik.Engine.Core.FileSystem;
using Karpik.Engine.Shared.Modding;
using Karpik.Engine.Shared.Modding.Lua;
using Karpik.Engine.Shared.Network.Core;
using Xunit;

/// <summary>AC-4: projection identity equality, change detection and the Debug/Release slice requirement.</summary>
[Collection(nameof(WorkingDirectoryCollection))]
public sealed class ModAdmissionProjectionTests
{
    private const long ProtocolHash = 0x1337_5EED;

    [LuaCaptureFact]
    public async Task Equal_packages_match_and_one_changed_client_byte_is_a_debug_mismatch()
    {
        using var tree = new ProjectionTree();
        tree.Write("return 1");
        var composition = await tree.CompositionAsync(ExecutionSide.Client);
        var server = ServerState(composition, compareIdentity: true);

        var accepted = Decide(server, ClientRequest(composition));
        Assert.Equal(AdmissionReason.Accepted, accepted.Reason);

        tree.Write("return 2");
        var changed = await tree.CompositionAsync(ExecutionSide.Client);
        var decision = Decide(server, ClientRequest(changed));
        Assert.Equal(AdmissionReason.DebugHashMismatch, decision.Reason);
        Assert.Equal("probe", ModId(decision));
    }

    [LuaCaptureFact]
    public async Task Exchange_does_not_read_the_installed_package_again()
    {
        using var tree = new ProjectionTree();
        tree.Write("return 1");
        var composition = await tree.CompositionAsync(ExecutionSide.Client);
        var server = ServerState(composition, compareIdentity: true);
        var request = ClientRequest(composition);

        Directory.Move(Path.Combine(tree.Root, "Mods", "probe"), Path.Combine(tree.Root, "Mods", "probe-renamed"));

        Assert.Equal(AdmissionReason.Accepted, Decide(server, request).Reason);
    }

    [LuaCaptureFact]
    public async Task Missing_client_slice_fails_preparation_when_identity_is_compared()
    {
        using var tree = new ProjectionTree(withClient: false);
        tree.Write(string.Empty);
        var composition = await tree.CompositionAsync(ExecutionSide.Server);

        var error = Assert.Throws<InvalidDataException>(() => LuaModAdmissionPolicy.CaptureClientProjections(composition, default));

        Assert.Contains("probe", error.Message);
    }

    [LuaCaptureFact]
    public async Task Release_preparation_does_not_require_the_client_slice()
    {
        using var tree = new ProjectionTree(withClient: false);
        tree.Write(string.Empty);
        var composition = await tree.CompositionAsync(ExecutionSide.Server);

        var input = LuaModAdmissionPolicy.Build(ExecutionSide.Server, composition, [], null,
            compareIdentity: false, cancellationToken: default);

        Assert.NotNull(input);
        var state = new NetworkAdmissionState();
        input!.Publish(state);
        Assert.True(state.HasRequiredClientMods);
    }

    [LuaCaptureFact]
    public async Task Debug_server_rejects_a_shared_slice_changed_after_preparation()
    {
        using var tree = new ProjectionTree();
        tree.Write("return 1");
        var composition = await tree.CompositionAsync(ExecutionSide.Server);
        File.WriteAllText(Path.Combine(tree.Root, "Mods", "probe", "Shared", "main.lua"), "return { changed = true }");

        var error = Assert.Throws<InvalidDataException>(() => ServerState(composition, compareIdentity: true));
        Assert.Contains("Shared Lua slice changed", error.Message);
    }

    private static NetworkAdmissionState ServerState(ModStartupDependencies composition, bool compareIdentity)
    {
        var definition = composition.PackagesById["probe"].Definition;
        using var container = new ModContainer(definition, new StubRuntime());
        var projections = compareIdentity ? LuaModAdmissionPolicy.CaptureClientProjections(composition, default) : null;
        var input = LuaModAdmissionPolicy.Build(ExecutionSide.Server, composition, [container], null,
            compareIdentity, default, projections);
        Assert.NotNull(input);
        var state = new NetworkAdmissionState();
        input!.Publish(state);
        return state;
    }

    private static Request ClientRequest(ModStartupDependencies composition)
    {
        var input = LuaModAdmissionPolicy.Build(ExecutionSide.Client, composition, [], null,
            compareIdentity: false, cancellationToken: default);
        Assert.NotNull(input);
        var state = new NetworkAdmissionState();
        input!.Publish(state);
        var body = new byte[AdmissionCodec.MaxRequestBytes];
        int length = state.WriteClientRequest(body, ProtocolHash);
        Assert.True(length > 0);
        Assert.True(AdmissionCodec.TryReadRequestHeader(body.AsSpan(0, length), out var header));
        return new Request(header, body[..length]);
    }

    private static AdmissionDecision Decide(NetworkAdmissionState state, Request request)
    {
        var header = request.Header;
        return state.EvaluateServer(in header, request.Body.AsSpan(AdmissionCodec.RequestHeaderBytes),
            header.ProtocolSchemaHash);
    }

    private static string? ModId(AdmissionDecision decision)
    {
        Span<byte> buffer = stackalloc byte[AdmissionCodec.MaxModIdBytes];
        int length = decision.CopyModIdTo(buffer);
        return length == 0 ? null : System.Text.Encoding.UTF8.GetString(buffer[..length]);
    }

    private readonly record struct Request(AdmissionRequestHeader Header, byte[] Body);

    private sealed class StubRuntime : IScriptRuntime
    {
        public void Load() { }
        public void Start() { }
        public void Update(double dt) { }
        public void FixedUpdate(double fixedDt) { }
        public void Destroy() { }
        public void Unload() { }
        public void Dispose() { }
    }

    private sealed class ProjectionTree(bool withClient = true) : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("karpik-admission-projection-").FullName;

        public void Write(string clientSource)
        {
            string mod = Directory.CreateDirectory(Path.Combine(Root, "Mods", "probe")).FullName;
            Directory.CreateDirectory(Path.Combine(mod, "Shared"));
            File.WriteAllText(Path.Combine(mod, "mod_info.json"), """{"id":"probe","requiredForClient":true}""");
            File.WriteAllText(Path.Combine(mod, "Shared", "main.lua"), "return {}");
            if (!withClient) return;
            Directory.CreateDirectory(Path.Combine(mod, "Client"));
            File.WriteAllText(Path.Combine(mod, "Client", "main.lua"), clientSource);
        }

        public async Task<ModStartupDependencies> CompositionAsync(ExecutionSide side)
        {
            var registry = CreateRegistry();
            await registry.Scan(side);
            return registry.ResolveStartupDependencies(
                side == ExecutionSide.Client ? AssetTarget.Client : AssetTarget.Server,
                new Dictionary<string, ModCookedAvailability>(), default);
        }

        private ModsRegistry CreateRegistry()
        {
            string previous = Environment.CurrentDirectory;
            PhysicalFileSystem fileSystem;
            try
            {
                Environment.CurrentDirectory = Root;
                fileSystem = new PhysicalFileSystem();
            }
            finally
            {
                Environment.CurrentDirectory = previous;
            }
            return new ModsRegistry(fileSystem: fileSystem);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}