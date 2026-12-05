using System.Collections.Frozen;
using System.Collections.Immutable;
using Karpik.Content.Core;
using Karpik.Engine.Shared.Modding;
using Karpik.Engine.Shared.Modding.Lua;
using Xunit;

/// <summary>AC-1: the required client closure is derived from the published composition only.</summary>
public sealed class ModAdmissionClosureTests
{
    [Fact]
    public void Only_mods_flagged_required_for_client_are_roots()
    {
        var composition = Composition(Mod("root", required: true), Mod("plain"));

        Assert.Equal(["root"], LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Mandatory_shared_and_client_edges_are_included_transitively()
    {
        var composition = Composition(
            Mod("root", required: true, shared: [Edge("shared")], client: [Edge("client")]),
            Mod("shared", shared: [Edge("deep")]),
            Mod("client"),
            Mod("deep"));

        Assert.Equal(["client", "deep", "root", "shared"],
            LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Server_edges_are_never_traversed()
    {
        var composition = Composition(
            Mod("root", required: true, server: [Edge("server-only")]),
            Mod("server-only"));

        Assert.Equal(["root"], LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Optional_edges_are_not_promoted_even_when_the_target_is_installed()
    {
        var composition = Composition(
            Mod("root", required: true, shared: [Edge("optional", optional: true)],
                client: [Edge("optional", optional: true)]),
            Mod("optional"));

        Assert.Equal(["root"], LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void A_target_reached_optionally_and_mandatorily_is_required()
    {
        var composition = Composition(
            Mod("a-root", required: true, shared: [Edge("target", optional: true)]),
            Mod("b-root", required: true, client: [Edge("target")]),
            Mod("target"));

        Assert.Equal(["a-root", "b-root", "target"],
            LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Required_closure_is_in_ordinal_order()
    {
        var composition = Composition(
            Mod("z-root", required: true, shared: [Edge("m-mid")]),
            Mod("a-root", required: true, shared: [Edge("b-low")]),
            Mod("m-mid"),
            Mod("b-low"));

        Assert.Equal(["a-root", "b-low", "m-mid", "z-root"],
            LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Optional_edge_to_a_mod_outside_the_active_set_is_skipped()
    {
        var composition = Composition(
            Mod("root", required: true, shared: [Edge("disabled", optional: true)]));

        Assert.Equal(["root"], LuaModAdmissionPolicy.RequiredClientMods(composition).ToArray());
    }

    [Fact]
    public void Mandatory_edge_to_a_mod_outside_the_active_set_is_rejected()
    {
        var error = Assert.Throws<InvalidDataException>(() => LuaModAdmissionPolicy.RequiredClientMods(
            Composition(Mod("root", required: true, shared: [Edge("disabled")]))));

        Assert.Contains("root", error.Message);
        Assert.Contains("disabled", error.Message);
    }

    [Fact]
    public void Content_only_mod_cannot_be_a_required_client_root()
    {
        var error = Assert.Throws<InvalidDataException>(() => LuaModAdmissionPolicy.RequiredClientMods(
            Composition(Mod("art", required: true, contentOnly: true))));

        Assert.Contains("art", error.Message);
    }

    private readonly record struct Entry(string Id, bool Required, bool ContentOnly,
        ModDependencyManifest Dependencies);

    private static Entry Mod(string id, bool required = false, bool contentOnly = false,
        ImmutableArray<ModDependencyDeclaration> shared = default,
        ImmutableArray<ModDependencyDeclaration> client = default,
        ImmutableArray<ModDependencyDeclaration> server = default) =>
        new(id, required, contentOnly, new ModDependencyManifest(
            shared.IsDefault ? ImmutableArray<ModDependencyDeclaration>.Empty : shared,
            client.IsDefault ? ImmutableArray<ModDependencyDeclaration>.Empty : client,
            server.IsDefault ? ImmutableArray<ModDependencyDeclaration>.Empty : server));

    private static ModDependencyDeclaration Edge(string id, bool optional = false) =>
        new(id, optional, null, null);

    private static ModStartupDependencies Composition(params Entry[] entries)
    {
        var packages = new Dictionary<string, DiscoveredMod>(StringComparer.Ordinal);
        var nodes = new Dictionary<string, ModDependencyNode>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var metadata = new ModMetaData(entry.Id, entry.Id, "author", "1.0.0", "description",
                contentOnly: entry.ContentOnly, requiredForClient: entry.Required);
            string directory = Path.Combine("/mods", entry.Id);
            var definition = new ModDefinition(metadata, directory);
            packages.Add(entry.Id, new DiscoveredMod(definition, entry.Dependencies, null, "00", directory));
            nodes.Add(entry.Id,
                new ModDependencyNode(entry.Id, "1.0.0", entry.Dependencies, false, ModCookedAvailability.Absent));
        }
        return new ModStartupDependencies(AssetTarget.Server, nodes.ToFrozenDictionary(StringComparer.Ordinal),
            new ModDependencyResolution([], FrozenDictionary<string, FrozenSet<string>>.Empty, FrozenSet<string>.Empty),
            ImmutableArray<ModDefinition>.Empty, packages.ToFrozenDictionary(StringComparer.Ordinal));
    }
}