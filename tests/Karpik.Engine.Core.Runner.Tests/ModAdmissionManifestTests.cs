using Karpik.Content.Core;
using Karpik.Engine.Core;
using Karpik.Engine.Shared.Modding;
using Karpik.Engine.Shared.Modding.Lua;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>AC-2: the optional <c>requiredForClient</c> manifest flag and today's default composition.</summary>
[Collection(nameof(WorkingDirectoryCollection))]
public sealed class ModAdmissionManifestTests
{
    [Fact]
    public async Task Absent_flag_defaults_to_false_and_keeps_todays_empty_requirement()
    {
        using var tree = new ModTree();
        tree.WriteMod("probe", """{"id":"probe"}""");
        var registry = tree.CreateRegistry();

        await registry.Scan(ExecutionSide.Server);

        Assert.False(Assert.Single(registry.GetMods()).MetaData.RequiredForClient);
        var composition = registry.ResolveStartupDependencies(AssetTarget.Server,
            new Dictionary<string, ModCookedAvailability>(), default);
        Assert.Empty(LuaModAdmissionPolicy.RequiredClientMods(composition));
    }

    [Fact]
    public async Task Non_boolean_flag_rejects_the_mod_and_names_its_directory()
    {
        using var tree = new ModTree();
        string directory = tree.WriteMod("probe", """{"id":"probe","requiredForClient":"yes"}""");
        string path = Path.Combine(directory, "mod_info.json");
        var logger = new RegistryLogger();
        var registry = tree.CreateRegistry(logger);

        await registry.Scan(ExecutionSide.Server);

        string error = Assert.Single(logger.Errors);
        Assert.Contains("requiredForClient must be a JSON boolean", error);
        Assert.Contains(directory, error);
        Assert.True(File.Exists(path));
        Assert.Empty(registry.GetMods());
    }

    [Fact]
    public async Task True_flag_is_published_on_the_definition()
    {
        using var tree = new ModTree();
        tree.WriteMod("probe", """{"id":"probe","requiredForClient":true}""");
        var registry = tree.CreateRegistry();

        await registry.Scan(ExecutionSide.Server);

        Assert.True(Assert.Single(registry.GetMods()).MetaData.RequiredForClient);
    }

    private sealed class RegistryLogger : ILogger<IModsRegistry>
    {
        public List<string> Errors { get; } = [];
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(level)) Errors.Add(formatter(state, error));
        }
    }

    private sealed class ModTree : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("karpik-admission-manifest-").FullName;

        public string WriteMod(string folder, string metadata)
        {
            string directory = Directory.CreateDirectory(Path.Combine(Root, "Mods", folder)).FullName;
            File.WriteAllText(Path.Combine(directory, "mod_info.json"), metadata);
            return directory;
        }

        public ModsRegistry CreateRegistry(ILogger<IModsRegistry>? logger = null) =>
            FromRoot(() => new ModsRegistry(assetsManager: null!, logger ?? NullLogger<IModsRegistry>.Instance));

        public T FromRoot<T>(Func<T> create)
        {
            string previous = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = Root;
                return create();
            }
            finally
            {
                Environment.CurrentDirectory = previous;
            }
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}