using FluentAssertions;

namespace AgentPlatform.ArchitectureTests;

/// <summary>Async conventions for the service layer: no fire-and-forget, no sync-over-async in src/.</summary>
public class AsyncConventionTests
{
    [Theory]
    [InlineData("async void", "fire-and-forget async void")]
    [InlineData(".GetAwaiter().GetResult()", "sync-over-async blocking")]
    [InlineData(".Wait()", "sync-over-async blocking")]
    public void Source_avoids_banned_async_patterns(string pattern, string reason)
    {
        var violations = SourceFiles()
            .Where(file => File.ReadAllText(file).Contains(pattern, StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(RepoRoot(), file))
            .ToArray();

        violations.Should().BeEmpty($"src/ must not contain {reason}");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "AgenticWorkPlatform.sln")) &&
               !File.Exists(Path.Combine(dir.FullName, "AgenticWorkPlatform.slnx")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("test layout must sit under the repository root");
        return dir!.FullName;
    }

    private static IEnumerable<string> SourceFiles()
    {
        var src = Path.Combine(RepoRoot(), "src");
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            {
                continue;
            }

            yield return file;
        }
    }
}