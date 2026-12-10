using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace ComputerUseServer.Tests;

public static class RepoLocator
{
    public static string FindRepoRoot()
    {
        string?[] startCandidates =
        {
            AppContext.BaseDirectory,
            Environment.CurrentDirectory,
            Path.GetDirectoryName(GetThisSourceFilePath())
        };

        foreach (string? candidate in startCandidates)
        {
            string? found = TryFindRepoRootFromDirectory(candidate);
            if (found != null)
                return found;
        }

        throw new DirectoryNotFoundException("Could not locate agycomputer repository root.");
    }

    internal static string? TryFindRepoRootFromDirectory(string? startDirectory)
    {
        if (string.IsNullOrWhiteSpace(startDirectory) || !Directory.Exists(startDirectory))
            return null;

        var dir = new DirectoryInfo(startDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static string GetThisSourceFilePath([CallerFilePath] string path = "") => path;
}

public class PluginComplianceTests
{
    private static readonly HashSet<string> AllowedPluginJsonKeys = new(StringComparer.Ordinal)
    {
        "name", "description", "logo", "suggestedPrompts", "displayName",
        "version", "author", "homepage", "repository", "disabled"
    };

    [Fact]
    public void RepoLocatorFindsRepoRootReliablyEvenFromOutOfTreePaths()
    {
        string root = RepoLocator.FindRepoRoot();
        Assert.True(File.Exists(Path.Combine(root, "plugin.json")));
        Assert.True(Directory.Exists(Path.Combine(root, "src")));

        // Out-of-tree temp path returns null from single-dir walk, verifying fallback resilience under --artifacts-path.
        string isolatedTemp = Path.Combine(Path.GetTempPath(), $"agy_outoftree_{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedTemp);
        try
        {
            Assert.Null(RepoLocator.TryFindRepoRootFromDirectory(isolatedTemp));
        }
        finally
        {
            Directory.Delete(isolatedTemp, recursive: true);
        }
    }

    [Fact]
    public void AllPluginAndSourceFilesHaveNoUtf8Bom()
    {
        string root = RepoLocator.FindRepoRoot();
        var relPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".gitignore",
            "README.md",
            "LICENSE",
            "assets/logo.svg",
            "plugin.json",
            "mcp_config.example.json",
            "install.ps1",
            "server.py",
            "rules/AGENTS.md",
            "skills/computer-use/SKILL.md",
            "skills/cdp-browser/SKILL.md",
            "docs/api.md",
            "docs/guidance.md",
            "repl/worker.mjs",
            "scripts/cdp_helper.py",
            "src/ComputerUseServer.csproj",
            "tests/ComputerUseServer.Tests/ComputerUseServer.Tests.csproj",
            "tests/test_cdp_helper.py"
        };

        foreach (var cs in Directory.GetFiles(Path.Combine(root, "src"), "*.cs"))
            relPaths.Add(Path.GetRelativePath(root, cs));

        foreach (var cs in Directory.GetFiles(Path.Combine(root, "tests", "ComputerUseServer.Tests"), "*.cs"))
            relPaths.Add(Path.GetRelativePath(root, cs));

        foreach (var rel in relPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string full = Path.Combine(root, rel);
            Assert.True(File.Exists(full), $"Expected file missing: {rel}");
            byte[] bytes = File.ReadAllBytes(full);
            bool hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            Assert.False(hasBom, $"File '{rel}' must not contain a UTF-8 BOM.");
        }
    }

    [Fact]
    public void PluginJsonConformsToAgySchema()
    {
        string root = RepoLocator.FindRepoRoot();
        string jsonText = File.ReadAllText(Path.Combine(root, "plugin.json"));
        var obj = JsonNode.Parse(jsonText)!.AsObject();

        foreach (var kv in obj)
            Assert.Contains(kv.Key, AllowedPluginJsonKeys);

        Assert.Equal("computer-use", obj["name"]?.GetValue<string>());
        var prompts = obj["suggestedPrompts"]?.AsArray();
        Assert.NotNull(prompts);
        Assert.InRange(prompts!.Count, 1, 3);
    }

    [Fact]
    public void SkillMdStartsWithFrontmatterAndHasNameAndDescription()
    {
        string root = RepoLocator.FindRepoRoot();
        string text = File.ReadAllText(Path.Combine(root, "skills", "computer-use", "SKILL.md"));
        Assert.StartsWith("---", text);
        Assert.Contains("name: computer-use", text);
        Assert.Contains("description:", text);
    }

    [Fact]
    public void CdpBrowserSkillStartsWithFrontmatterAndDocumentsCdpHelper()
    {
        string root = RepoLocator.FindRepoRoot();
        string text = File.ReadAllText(Path.Combine(root, "skills", "cdp-browser", "SKILL.md"));
        Assert.StartsWith("---", text);
        Assert.Contains("name: cdp-browser", text);
        Assert.Contains("description:", text);
        Assert.Contains("cdp_helper.py", text);
    }

    [Fact]
    public void AgentsMdHasNoFrontmatterPreservesSpecializationAndAvoidsSingleBrittleId()
    {
        string root = RepoLocator.FindRepoRoot();
        string agentsText = File.ReadAllText(Path.Combine(root, "rules", "AGENTS.md"));
        string skillText = File.ReadAllText(Path.Combine(root, "skills", "computer-use", "SKILL.md"));
        string cdpSkillText = File.ReadAllText(Path.Combine(root, "skills", "cdp-browser", "SKILL.md"));
        string guidanceText = File.ReadAllText(Path.Combine(root, "docs", "guidance.md"));
        string apiText = File.ReadAllText(Path.Combine(root, "docs", "api.md"));
        string readmeText = File.ReadAllText(Path.Combine(root, "README.md"));

        Assert.False(agentsText.TrimStart().StartsWith("---"), "rules/AGENTS.md must not have YAML frontmatter.");
        Assert.True(
            Encoding.UTF8.GetByteCount(agentsText) <= 1600,
            $"rules/AGENTS.md should stay compact (<=1600 UTF-8 bytes), actual: {Encoding.UTF8.GetByteCount(agentsText)}.");
        Assert.Contains("NVDA/센스리더", agentsText);
        Assert.Contains("ego-browser", agentsText);
        Assert.Contains("cdp-browser", agentsText);
        Assert.Contains("computer_js", agentsText);
        Assert.Contains("UIPI", agentsText);
        Assert.Contains("Screen Curtain", agentsText);
        Assert.Contains("xvsrd.exe", agentsText);
        Assert.Contains("Ctrl+Alt+\\", agentsText);

        // Verify docs/rules acknowledge BOTH the canonical server ID and namespaced variants
        // rather than hardcoding a single brittle MCP server/tool prefix!
        Assert.Contains("computer-use-desktop", agentsText);
        Assert.Contains("computer-use_computer-use-desktop", agentsText);
        Assert.Contains("computer-use-desktop", skillText);
        Assert.Contains("computer-use_computer-use-desktop", skillText);

        string[] brittlePrefixes =
        {
            "mcp_computer-use-desktop_",
            "mcp_computer-use_computer-use-desktop_"
        };
        var personalUserPathRegex = new Regex(
            @"(?i)\b[A-Z]:\\Users\\(?!<|your|user(?:name)?\b|%|example)[A-Za-z0-9._-]+\\",
            RegexOptions.CultureInvariant);

        (string Name, string Content)[] docFiles =
        {
            ("rules/AGENTS.md", agentsText),
            ("skills/computer-use/SKILL.md", skillText),
            ("skills/cdp-browser/SKILL.md", cdpSkillText),
            ("docs/guidance.md", guidanceText),
            ("docs/api.md", apiText),
            ("README.md", readmeText)
        };
        foreach (var (name, content) in docFiles)
        {
            foreach (string forbidden in brittlePrefixes)
            {
                Assert.True(!content.Contains(forbidden, StringComparison.OrdinalIgnoreCase),
                    $"File '{name}' should not hardcode single brittle tool prefix '{forbidden}'.");
            }
            Assert.False(personalUserPathRegex.IsMatch(content),
                $"File '{name}' must not contain a hardcoded local user profile path.");
        }

        Assert.Contains("Screen Curtain", guidanceText);
        Assert.Contains("xvsrd.exe", guidanceText);
        Assert.Contains("Ctrl+Alt+\\", guidanceText);
    }
}
