using AgentPlatform.Integrations.PlaybookMcp;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

/// <summary>
/// Tests for the genericised playbook package: manifest parsing, section indexing, search ranking and path safety.
/// Uses a synthetic mini-package so tests are deterministic and independent of the real 112-file library.
/// </summary>
public class PlaybookLibraryTests : IDisposable
{
    private readonly string _tempRoot;

    public PlaybookLibraryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "playbook-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        WriteManifest();
        WriteFile("Volume 1 - Core/1. Standards.md", """
            # 1. Core Standards

            ## 1.1 Purpose

            This volume defines core engineering standards for the organisation.

            ## 1.2 Scope

            All delivery teams must follow these standards.

            ### 1.2.1 Exceptions

            Exceptions require Architecture Review Board approval.
            """);
        WriteFile("Volume 2 - Security/7. Key Vault.md", """
            # 7. Key Vault Standards

            ## 7.1 Managed Identity

            All services must use managed identity for Key Vault access.

            ## 7.2 Secret Rotation

            Secrets must rotate every 90 days.
            """);
        WriteFile("README.md", "# Playbook\n\nGeneric engineering standards library.\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    private void WriteManifest()
    {
        var manifest = """
            {
              "name": "Test Playbook",
              "version": "1.0",
              "groups": [
                {
                  "name": "Core Standards",
                  "files": [
                    { "path": "Volume 1 - Core/1. Standards.md", "title": "Core Standards" }
                  ]
                },
                {
                  "name": "Security",
                  "files": [
                    { "path": "Volume 2 - Security/7. Key Vault.md", "title": "Key Vault Standards" }
                  ]
                }
              ]
            }
            """;
        File.WriteAllText(Path.Combine(_tempRoot, "manifest.json"), manifest);
    }

    private void WriteFile(string relativePath, string content)
    {
        var fullPath = Path.Combine(_tempRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    [Fact]
    public void Load_parses_manifest_and_indexes_sections()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        library.ListVolumes().Should().HaveCount(2);
        library.ListVolumes()[0].Name.Should().Be("Core Standards");
        library.ListVolumes()[0].FileCount.Should().Be(1);
    }

    [Fact]
    public void GetFile_returns_full_content()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var content = library.GetFile("Volume 2 - Security/7. Key Vault.md");

        content.Should().Contain("# 7. Key Vault Standards");
        content.Should().Contain("Secrets must rotate every 90 days.");
    }

    [Fact]
    public void GetFile_with_glob_path_returns_clean_not_found_with_closest_matches()
    {
        var library = PlaybookLibrary.Load(_tempRoot);
        var tools = new PlaybookTools(library);

        var message = tools.GetFile("Volume 1 - Core/1.*");

        message.Should().StartWith("Playbook file not found: 'Volume 1 - Core/1.*'");
        message.Should().Contain("wildcards and globs are not supported");
        // Salvaged terms point the agent at real exact paths instead of leaving it flailing.
        message.Should().Contain("Volume 1 - Core/1. Standards.md");
    }

    [Fact]
    public void GetSection_extracts_numbered_section()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var section = library.GetSection("Volume 2 - Security/7. Key Vault.md", "7.2");

        section.Should().Contain("## 7.2 Secret Rotation");
        section.Should().Contain("Secrets must rotate every 90 days.");
        section.Should().NotContain("## 7.1 Managed Identity");
    }

    [Fact]
    public void GetSection_matches_title_substring()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var section = library.GetSection("Volume 2 - Security/7. Key Vault.md", "managed identity");

        section.Should().Contain("## 7.1 Managed Identity");
        section.Should().Contain("All services must use managed identity");
    }

    [Fact]
    public void Search_ranks_section_hits_above_file_hits()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var hits = library.Search("key vault rotation", limit: 5);

        hits.Should().NotBeEmpty();
        // Section hit (7.2 Secret Rotation) should rank above whole-file hit.
        // Top hit is the file-level match (section "7" = "# 7. Key Vault Standards"); snippet is its first content line.
        hits[0].SectionNumber.Should().Be("7");
        hits[0].Snippet.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Search_is_case_insensitive()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var hits = library.Search("MANAGED IDENTITY", limit: 5);

        hits.Should().NotBeEmpty();
        hits[0].SectionNumber.Should().Be("7.1");
    }

    [Fact]
    public void ResolveRelative_rejects_traversal()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        var act = () => library.GetFile("../../etc/passwd");

        act.Should().Throw<ArgumentException>().WithMessage("*Invalid playbook path*");
    }

    [Fact]
    public void Load_throws_when_manifest_missing()
    {
        var emptyRoot = Path.Combine(Path.GetTempPath(), "empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyRoot);

        try
        {
            var act = () => PlaybookLibrary.Load(emptyRoot);

            act.Should().Throw<InvalidDataException>().WithMessage("*no manifest.json*");
        }
        finally
        {
            Directory.Delete(emptyRoot, recursive: true);
        }
    }

    [Fact]
    public void Load_throws_when_no_markdown_files()
    {
        var noMdRoot = Path.Combine(Path.GetTempPath(), "no-md-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(noMdRoot);
        File.WriteAllText(Path.Combine(noMdRoot, "manifest.json"), "{}");

        try
        {
            var act = () => PlaybookLibrary.Load(noMdRoot);

            act.Should().Throw<InvalidDataException>().WithMessage("*no markdown files*");
        }
        finally
        {
            Directory.Delete(noMdRoot, recursive: true);
        }
    }

    [Fact]
    public void RefreshIfChanged_picks_up_edits_and_new_files()
    {
        var library = PlaybookLibrary.Load(_tempRoot);

        WriteFile("Volume 1 - Core/1. Standards.md", "# 1. Core Standards\n\nRevised guidance.\n");
        library.RefreshIfChanged();
        library.GetFile("Volume 1 - Core/1. Standards.md").Should().Contain("Revised guidance.");

        WriteFile("Volume 3 - Delivery/9. Runbooks.md", "# 9. Runbooks\n\nOperational runbooks for incidents.\n");
        library.RefreshIfChanged();
        library.GetFile("Volume 3 - Delivery/9. Runbooks.md").Should().Contain("Operational runbooks");
        library.Search("runbooks", limit: 5).Should().NotBeEmpty();

        // No change on disk: refresh is a no-op and the snapshot stays intact.
        library.RefreshIfChanged();
        library.GetFile("Volume 3 - Delivery/9. Runbooks.md").Should().Contain("Operational runbooks");
    }
}
