using System.Text.RegularExpressions;
using Xunit;

namespace Karpik.Engine.Sdk.IntegrationTests;

/// <summary>
/// Static composition emits direct factories for every ECS system into the game
/// host launcher assembly, so module systems must be visible from that assembly.
/// Internal systems silently drop out of the generated composition (Dynamic mode
/// activates them through in-assembly Autofac registration) and crash static
/// hosts at startup with "service has not been registered".
/// [RuntimeSystem] types are excluded from that composition by design: their
/// instances are created and registered through ISystemRuntimeRegistry.AddInstance,
/// so visibility from the launcher assembly is not required for them.
/// </summary>
public sealed class EcsSystemVisibilitySourceTests
{
    private static readonly Regex InternalSystemPattern = new(
        @"^\s*internal\s+(?:sealed\s+|static\s+)*class\s+\w+[^\r\n:]*:\s*[^\r\n]*ISystem",
        RegexOptions.Compiled | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex RuntimeSystemAttribute = new(
        @"^\s*\[\s*RuntimeSystem\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void ModuleEcsSystems_AreVisibleFromHostLauncherAssemblies()
    {
        string modulesRoot = Path.Combine(GetRepositoryRoot(), "Modules");
        Assert.True(Directory.Exists(modulesRoot), $"Modules directory is missing: {modulesRoot}");

        List<string> violations = [];
        foreach (string sourceFile in Directory.EnumerateFiles(modulesRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(sourceFile).EndsWith(".Generated.cs", StringComparison.Ordinal))
            {
                continue;
            }

            string source = File.ReadAllText(sourceFile);
            foreach (Match match in InternalSystemPattern.Matches(source))
            {
                if (IsRuntimeSystemDeclaration(source, match.Index))
                {
                    continue;
                }

                violations.Add($"{sourceFile}: {match.Value.Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "Module ECS systems must not be internal (invisible to generated static composition):" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("internal sealed class Probe : ISystemUpdate\n{ }", false)]
    [InlineData("[RuntimeSystem]\ninternal sealed class Probe : ISystemUpdate\n{ }", true)]
    [InlineData("[RuntimeSystem, SequentialSystem]\ninternal sealed class Probe : ISystemUpdate\n{ }", true)]
    [InlineData("[RuntimeSystem,\n SequentialSystem]\ninternal sealed class Probe : ISystemUpdate\n{ }", true)]
    [InlineData("// [RuntimeSystem] in a comment\ninternal sealed class Probe : ISystemUpdate\n{ }", false)]
    [InlineData("[Export]\ninternal sealed class Probe : ISystemUpdate\n{ }", false)]
    public void RuntimeSystemDeclarations_AreNotVisibilityViolations(string source, bool expected)
    {
        Match match = Assert.Single(InternalSystemPattern.Matches(source));
        Assert.Equal(expected, IsRuntimeSystemDeclaration(source, match.Index));
    }

    /// <summary>
    /// Attribute block of the declaration is the run of non-blank lines directly above it;
    /// the marker must open a real attribute line, not appear inside a comment.
    /// </summary>
    private static bool IsRuntimeSystemDeclaration(string source, int declarationIndex)
    {
        int blockStart = declarationIndex;
        while (blockStart > 0)
        {
            int previousLineEnd = source.LastIndexOf('\n', blockStart - 1);
            if (previousLineEnd < 0)
            {
                break;
            }

            int previousLineStart = source.LastIndexOf('\n', previousLineEnd - 1) + 1;
            string line = source[previousLineStart..previousLineEnd];
            if (line.Trim().Length == 0)
            {
                break;
            }

            blockStart = previousLineStart;
        }

        foreach (string line in source[blockStart..declarationIndex].Split('\n'))
        {
            if (RuntimeSystemAttribute.IsMatch(line))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetRepositoryRoot() =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}
