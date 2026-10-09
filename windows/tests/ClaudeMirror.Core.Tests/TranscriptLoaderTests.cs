using Xunit;

namespace ClaudeMirror.Core.Tests;

public class TranscriptLoaderTests : FixtureBase
{
    [Fact]
    public void LoadsFixturesAndSkipsNonUsageLines()
    {
        var loader = new TranscriptLoader();
        var records = loader.LoadAll(FixtureClaudeRoot);

        // 6 assistant-with-usage lines across the three fixture files.
        Assert.Equal(6, records.Count);
        Assert.Equal(0, loader.DuplicateRecords);
        // 1 bridge-session + 2 queue-ops + 3 user lines + 1 malformed + 1 no-usage assistant.
        Assert.Equal(8, loader.SkippedLines);
    }

    [Fact]
    public void DeduplicatesReplayedLines()
    {
        using var temp = TempDir();
        var projectDir = Path.Combine(temp, "projects", "d--Repositories-demo-app");
        Directory.CreateDirectory(projectDir);

        var line = """{"type":"assistant","message":{"model":"claude-opus-5","usage":{"input_tokens":7,"output_tokens":8}},"uuid":"dup-1","timestamp":"2026-09-01T09:00:00Z","sessionId":"s1"}""" + "\n";
        File.WriteAllText(Path.Combine(projectDir, "a.jsonl"), line + line);

        var loader = new TranscriptLoader();
        var records = loader.LoadAll(temp);

        Assert.Single(records);
        Assert.Equal(1, loader.DuplicateRecords);
    }

    [Fact]
    public void MissingProjectsDirectoryYieldsEmpty()
    {
        using var temp = TempDir();
        var loader = new TranscriptLoader();
        Assert.Empty(loader.LoadAll(temp));
    }

    [Theory]
    [InlineData("d--Repositories-demo-app", "D:\\Repositories\\demo\\app")]
    [InlineData("E--work-other", "E:\\work\\other")]
    [InlineData("weird-folder", "weird\\folder")]
    public void DecodesProjectFolderNames(string folder, string expected)
    {
        Assert.Equal(expected, TranscriptLoader.DecodeProjectFolder(folder));
    }

    [Theory]
    [InlineData(@"D:\Repositories\my-app", "my-app")]
    [InlineData(@"e:\work\other\", "other")]
    [InlineData("solo", "solo")]
    public void FriendlyNameUsesLastSegment(string path, string expected)
    {
        Assert.Equal(expected, TranscriptLoader.FriendlyName(path));
    }
}
