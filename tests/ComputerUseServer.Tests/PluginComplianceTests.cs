using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace ComputerUseServer.Tests;

public static class RepoLocator
{
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "plugin.json")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate agycomputer repository root.");
    }
}

public class PluginComplianceTests
{
    private static readonly HashSet<string> AllowedPluginJsonKeys = new(StringComparer.Ordinal)
    {
        "name", "description", "logo", "suggestedPrompts", "displayName",
        "version", "author", "homepage", "repository", "disabled"
    };

    [Fact]
    public void AllPluginAndSourceFilesHaveNoUtf8Bom()
    {
        string root = RepoLocator.FindRepoRoot();
        var relPaths = new List<string>
        {
            ".gitignore",
            "plugin.json",
            "mcp_config.example.json",
            "install.ps1",
            "server.py",
            "rules/AGENTS.md",
            "skills/computer-use/SKILL.md",
            "docs/api.md",
            "docs/guidance.md",
            "repl/worker.mjs",
            "scripts/cdp_helper.py",
            "src/ComputerUseServer.csproj"
        };

        foreach (var cs in Directory.GetFiles(Path.Combine(root, "src"), "*.cs"))
            relPaths.Add(Path.GetRelativePath(root, cs));

        foreach (var rel in relPaths)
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
    public void AgentsMdHasNoFrontmatterPreservesSpecializationAndAvoidsSingleBrittleId()
    {
        string root = RepoLocator.FindRepoRoot();
        string text = File.ReadAllText(Path.Combine(root, "rules", "AGENTS.md"));
        Assert.False(text.TrimStart().StartsWith("---"), "rules/AGENTS.md must not have YAML frontmatter.");
        Assert.Contains("NVDA/센스리더", text);
        Assert.Contains("ego-browser", text);
        Assert.Contains("computer-use-desktop", text);
        Assert.Contains("UIPI", text);
        Assert.Contains("Screen Curtain", text);
        Assert.Contains("xvsrd.exe", text);
        Assert.Contains("Ctrl+Alt+\\", text);

        string guidance = File.ReadAllText(Path.Combine(root, "docs", "guidance.md"));
        Assert.Contains("Screen Curtain", guidance);
        Assert.Contains("xvsrd.exe", guidance);
        Assert.Contains("Ctrl+Alt+\\", guidance);
    }
}
