using DCFApixels.DragonECS;
using Karpik.Content.Core;
using Karpik.Engine.Core;
using Karpik.Engine.Core.FileSystem;
using Karpik.Engine.Core.Runner;
using Karpik.Engine.Shared.Modding;
using Karpik.Engine.Shared.Modding.Bindings;
using Karpik.Engine.Shared.Modding.Lua;
using Karpik.Engine.Shared.Network.Core;
using Karpik.Jobs;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>AC-3/AC-4/AC-17: admission preparation, publication and Debug-only slice requirements.</summary>
[Collection(nameof(WorkingDirectoryCollection))]
public sealed class ModAdmissionPreparationTests
{
    [LuaCaptureFact]
    public async Task Aborted_candidate_does_not_publish_and_activated_candidate_does()
    {
        using var f = new Fixture();
        f.Write("root", "return {}", requiredForClient: true);
        f.Write("extra", "return {}", requiredForClient: true);
        f.Disable("extra");
        await f.LoadAsync();
        var request = await f.ClientRequestAsync();
        f.Start(useScheduler: true);

        Assert.Equal(AdmissionReason.Accepted, f.Evaluate(request).Reason);

        var rejected = f.Prepare("root", "extra");
        rejected.Dispose(); // Staged but never activated: the published snapshot must not change.
        Assert.Equal(AdmissionReason.Accepted, f.Evaluate(request).Reason);

        using (var activated = f.Prepare("root", "extra"))
        {
            activated.PrepareActivation(default);
            activated.Activate();
            var decision = f.Evaluate(request);
            Assert.Equal(AdmissionReason.MissingRequiredMod, decision.Reason);
            Assert.Equal("extra", Fixture.ModId(decision));
            activated.RetirePrevious();
        }
    }

    [LuaCaptureFact]
    public async Task Evaluating_connections_does_not_prepare_the_composition_again()
    {
        using var f = new Fixture();
        f.Write("root", "return {}", requiredForClient: true);
        await f.LoadAsync();
        f.Start();
        var composition = f.Preparation.AcceptedComposition;
        var wire = f.Preparation.AcceptedWireProjection;
        int containers = f.Lifecycle.Containers.Count;
        var request = await f.ClientRequestAsync();

        for (int i = 0; i < 8; i++)
            Assert.Equal(AdmissionReason.Accepted, f.Evaluate(request).Reason);

        Assert.Same(composition, f.Preparation.AcceptedComposition);
        Assert.Same(wire, f.Preparation.AcceptedWireProjection);
        Assert.Equal(containers, f.Lifecycle.Containers.Count);
        Assert.Null(f.Preparation.PendingWireProjection);
    }

    [LuaCaptureFact]
    public async Task Startup_without_a_client_slice_fails_only_when_projection_identity_is_compared()
    {
        using var f = new Fixture();
        f.Write("root", "return {}", requiredForClient: true, withClient: false);
        await f.LoadAsync();

        if (LuaModAdmissionPolicy.CompareProjectionIdentity)
        {
            var error = Assert.Throws<InvalidDataException>(() => f.Start());
            Assert.Contains("root", error.Message);
        }
        else
        {
            f.Start();
            Assert.True(f.Admission.HasRequiredClientMods);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("karpik-admission-prep-").FullName;
        private readonly JobSystem _jobs = new(workerCount: 2, prefix: nameof(ModAdmissionPreparationTests));
        private readonly ComponentCallbackScope _scope = new();
        private readonly Application _application = new(Side.Server);
        private readonly ModsRegistry _registry;
        private readonly NetworkAdmissionState _admission = new();
        internal readonly ModsLifecycleManager Lifecycle;
        internal readonly EcsDefaultWorld World = new();
        internal readonly ComponentQueryPreparer Bindings;
        private MainThreadScheduler? _scheduler;
        private readonly LuaComponentRegistry _components = new(new ClrComponentBindings([]));
        private readonly ComponentSchemaRegistry _schemas = new();
        private LuaSimulationPreparation? _preparation;
        internal LuaSimulationPreparation Preparation => _preparation!;
        internal NetworkAdmissionState Admission => _admission;

        internal Fixture()
        {
            PhysicalFileSystem fs;
            string previous = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = _root;
                fs = new PhysicalFileSystem();
            }
            finally
            {
                Environment.CurrentDirectory = previous;
            }
            Job.Initialize(_jobs);
            _registry = new ModsRegistry(fileSystem: fs);
            Lifecycle = new ModsLifecycleManager(new LuaScriptLoader(fs, NullLogger<IScriptLoader>.Instance));
            Bindings = new ComponentQueryPreparer(World, _components.Bindings, _schemas, _scope);
        }

        internal void Write(string id, string source, bool requiredForClient, bool withClient = true)
        {
            string mod = Path.Combine(_root, "Mods", id);
            Directory.CreateDirectory(Path.Combine(mod, "Shared"));
            if (withClient) Directory.CreateDirectory(Path.Combine(mod, "Client"));
            File.WriteAllText(Path.Combine(mod, "mod_info.json"), requiredForClient
                ? $$"""{"id":"{{id}}","requiredForClient":true}"""
                : $$"""{"id":"{{id}}"}""");
            File.WriteAllText(Path.Combine(mod, "Shared", "main.lua"), source);
        }

        internal void Disable(string id) =>
            File.WriteAllText(Path.Combine(_root, "mods.json"), $$"""{"disabled":["{{id}}"]}""");

        internal async Task LoadAsync()
        {
            var startup = new LuaModSetPreparation(_registry, _application);
            await startup.PrepareAsync(default);
            startup.CompleteStartupWithoutContent(default);
        }

        internal void Start(bool useScheduler = false)
        {
            if (useScheduler)
                _scheduler = new MainThreadScheduler(Environment.CurrentManagedThreadId, NullLoggerFactory.Instance);
            _preparation = new LuaSimulationPreparation(_registry, Lifecycle, _application, new SystemRegistry(), new Time(),
                _components, _schemas, Bindings, _scope, new ScriptSystemOptions(),
                NullLogger<IScriptLoader>.Instance, mainThreadScheduler: _scheduler, admissionState: _admission);
            var start = Preparation.PrepareAsync(default).AsTask();
            if (_scheduler is { } scheduler) scheduler.RunUntilCompleted(start);
            else start.GetAwaiter().GetResult();
        }

        internal ISimulationCodeReloadCandidate Prepare(params string[] ids)
        {
            var basis = Preparation.AcceptedComposition!;
            var target = ModsRegistry.ComposeSelection(_registry.DiscoverSelection(basis, ids), []);
            var candidate = Preparation.PrepareLiveAsync(basis, target, default).AsTask();
            _scheduler!.RunUntilCompleted(candidate);
            return candidate.GetAwaiter().GetResult();
        }

        internal async Task<byte[]> ClientRequestAsync(long protocolSchemaHash = 0)
        {
            string previous = Environment.CurrentDirectory;
            PhysicalFileSystem fs;
            try
            {
                Environment.CurrentDirectory = _root;
                fs = new PhysicalFileSystem();
            }
            finally
            {
                Environment.CurrentDirectory = previous;
            }
            var registry = new ModsRegistry(fileSystem: fs);
            await registry.Scan(ExecutionSide.Client);
            var composition = registry.ResolveStartupDependencies(AssetTarget.Client,
                new Dictionary<string, ModCookedAvailability>(), default);
            var input = LuaModAdmissionPolicy.Build(ExecutionSide.Client, composition, [], null,
                compareIdentity: false, cancellationToken: default);
            Assert.NotNull(input);
            var state = new NetworkAdmissionState();
            input!.Publish(state);
            var body = new byte[AdmissionCodec.MaxRequestBytes];
            int length = state.WriteClientRequest(body, protocolSchemaHash);
            Assert.True(length > 0);
            return body[..length];
        }

        internal AdmissionDecision Evaluate(byte[] request)
        {
            Assert.True(AdmissionCodec.TryReadRequestHeader(request, out var header));
            return _admission.EvaluateServer(in header, request.AsSpan(AdmissionCodec.RequestHeaderBytes),
                header.ProtocolSchemaHash);
        }

        internal static string? ModId(AdmissionDecision decision)
        {
            Span<byte> buffer = stackalloc byte[AdmissionCodec.MaxModIdBytes];
            int length = decision.CopyModIdTo(buffer);
            return length == 0 ? null : System.Text.Encoding.UTF8.GetString(buffer[..length]);
        }

        public void Dispose()
        {
            _preparation?.Dispose();
            _scheduler?.Dispose();
            Lifecycle.Dispose();
            Bindings.Dispose();
            _scope.Dispose();
            World.Destroy();
            Job.ShutdownIfCurrent(_jobs);
            Directory.Delete(_root, recursive: true);
        }
    }
}